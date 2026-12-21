#include "LoafJson.hpp"
#include "LoafOperations.hpp"
#include "LoafRuntime.hpp"

#include <Core/Containers/HashMap.hpp>
#include <Core/Format.hpp>
#include <Core/IO/File.hpp>
#include <Crumb/Client/AddFiles.hpp>
#include <Crumb/Client/CheckoutFiles.hpp>
#include <Crumb/Client/DeleteFiles.hpp>
#include <Crumb/Client/DiffFiles.hpp>
#include <Crumb/Client/FileLocks.hpp>
#include <Crumb/Client/GetStatus.hpp>
#include <Crumb/Client/History.hpp>
#include <Crumb/Client/ListOpened.hpp>
#include <Crumb/Client/MoveFiles.hpp>
#include <Crumb/Client/PendingChanges.hpp>
#include <Crumb/Client/PrintFile.hpp>
#include <Crumb/Client/ReconcileFiles.hpp>
#include <Crumb/Client/ResolveFiles.hpp>
#include <Crumb/Client/RevertFiles.hpp>
#include <Crumb/Client/SubmitChange.hpp>
#include <Crumb/Client/SyncFiles.hpp>
#include <Crumb/Client/Workspace/Workspace.hpp>
#include <Crumb/Common/Depot/DepotPath.hpp>

namespace CR::Loaf {

namespace {

/// The most bytes of diff text or file content one event carries.
constexpr size_t kMaxTextBytes = 8 * kMiB;

template <typename T>
ClientResult<T> FromLocal(Result<T>&& result)
{
	if (!result)
	{
		return RemoteError(std::move(result.error()));
	}

	return std::move(*result);
}

Span<const String> AsSpan(const Array<String>& strings)
{
	return Span<const String>(strings.Data(), strings.Size());
}

Workspace& GetWorkspace(OperationContext& context)
{
	return context.pSession->GetWorkspace();
}

TransferOptions MakeTransfer(OperationContext& context)
{
	TransferOptions options;
	options.MaxConnections = GetWorkspace(context).GetConfig().TransferConnections;
	options.pTasks = &context.pRuntime->GetTasks();

	return options;
}

/// Reads the args' change, "default" or "p31", defaulting to the default change.
ClientResult<PendingChangeId> ReadPendingChange(OperationContext& context, StringView name = "change")
{
	const String text = context.Arg(name).ToString();

	if (text.IsEmpty())
	{
		return kDefaultPendingChange;
	}

	return FromLocal(ParsePendingChangeId(text.View()));
}

/// Counts of an opening result for the front end's toast.
JSONValue OpeningCountsToJson(size_t opened, Span<const OpenedRecord> refused, size_t skipped)
{
	JSONObject data;
	data.Set("opened", JSONValue(opened));
	data.Set("refused", OpenedRecordsToJson(refused));
	data.Set("skipped", JSONValue(skipped));

	return JSONValue(std::move(data));
}

/// The workspace's config, read from disk, and its have list's base change.
ClientResult<JSONValue> GetInfo(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	CR_TRY_ASSIGN(const ChangeId base, FromLocal(workspace.GetHaveList().GetBaseChange()));

	JSONObject data;
	data.Set("root", JSONValue(workspace.GetRoot()));
	data.Set("name", JSONValue(workspace.GetConfig().Name.View()));
	data.Set("server", JSONValue(workspace.GetConfig().Server.View()));
	data.Set("stream", JSONValue(workspace.GetConfig().Stream.View()));
	data.Set("baseChange", JSONValue(static_cast<uint64>(base)));

	return JSONValue(std::move(data));
}

/// Status of every file, or with all of every file the workspace has, and the numbered pending changes. Works offline
/// from the opened copy when the server can't be reached. With local, the opened copy isn't refreshed from the server
/// first, so the call writes nothing to the workspace's state: what a refresh made by watching that state must do.
ClientResult<JSONValue> GetWorkspaceStatus(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	StatusOptions options;
	options.bIncludeUnchanged = context.Arg("all").ToBool(false);
	options.bVerify = context.Arg("verify").ToBool(false);
	options.pTasks = &context.pRuntime->GetTasks();
	const bool local = context.Arg("local").ToBool(false);

	bool offline = false;
	String offline_reason;
	ClientResult<WorkspaceScan> scan = local
		? GetStatus(workspace, nullptr, options)
		: context.pSession->WithConnection<WorkspaceScan>([&](Connection& connection) {
			  return GetStatus(workspace, &connection, options);
		  });

	if (!scan && !scan.error().IsFromServer() && !context.pSession->IsConnected())
	{
		offline = true;
		offline_reason = scan.error().Message();
		scan = GetStatus(workspace, nullptr, options);
	}

	if (!scan)
	{
		return std::unexpected(std::move(scan.error()));
	}

	CR_TRY_ASSIGN(const ChangeId base, FromLocal(workspace.GetHaveList().GetBaseChange()));

	JSONArray changes;

	if (!offline)
	{
		ClientResult<Array<PendingChangeRecord>> pending =
			context.pSession->WithConnection<Array<PendingChangeRecord>>([](Connection& connection) {
				return ListPendingChanges(connection);
			});

		if (pending)
		{
			for (const PendingChangeRecord& record : *pending)
			{
				changes.PushBack(PendingChangeToJson(record));
			}
		}
		else if (!pending.error().IsFromServer() && !context.pSession->IsConnected())
		{
			offline = true;
			offline_reason = pending.error().Message();
		}
	}

	JSONArray files;
	files.Reserve(scan->Files.Size());

	for (const WorkspaceFileStatus& file : scan->Files)
	{
		files.PushBack(FileStatusToJson(file));
	}

	if (!options.bIncludeUnchanged)
	{
		context.AddLines(Cli::DescribeWorkspaceStatus(*scan));
	}

	JSONObject data;
	data.Set("root", JSONValue(workspace.GetRoot()));
	data.Set("name", JSONValue(workspace.GetConfig().Name.View()));
	data.Set("server", JSONValue(workspace.GetConfig().Server.View()));
	data.Set("stream", JSONValue(workspace.GetConfig().Stream.View()));
	data.Set("baseChange", JSONValue(static_cast<uint64>(base)));
	data.Set("offline", JSONValue(offline));
	data.Set("offlineReason", JSONValue(offline_reason.View()));
	data.Set("all", JSONValue(options.bIncludeUnchanged));
	data.Set("onDisk", JSONValue(scan->NumOnDisk));
	data.Set("hashed", JSONValue(scan->NumHashed));
	data.Set("files", JSONValue(std::move(files)));
	data.Set("changes", JSONValue(std::move(changes)));

	return JSONValue(std::move(data));
}

/// The stream's changes that touched the paths, newest first.
ClientResult<JSONValue> GetWorkspaceLog(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	LogOptions options;
	options.Paths = AsSpan(paths);
	options.MaxChanges = context.Arg("max").ToUInt32(500);
	CR_TRY_ASSIGN(
		const Array<ChangeRecord> changes,
		context.pSession->WithConnection<Array<ChangeRecord>>([&](Connection& connection) {
			return GetLog(workspace, connection, options);
		}));

	JSONArray array;
	array.Reserve(changes.Size());

	for (const ChangeRecord& change : changes)
	{
		array.PushBack(ChangeRecordToJson(change));
	}

	JSONObject data;
	data.Set("changes", JSONValue(std::move(array)));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> DescribeWorkspaceChange(OperationContext& context)
{
	const ChangeId change = ChangeId(context.Arg("change").ToUInt64());
	CR_TRY_ASSIGN(
		const ChangeDescription description,
		context.pSession->WithConnection<ChangeDescription>([&](Connection& connection) {
			return DescribeChange(connection, change);
		}));

	JSONArray files;
	files.Reserve(description.Files.Size());

	for (const FileRecord& file : description.Files)
	{
		files.PushBack(FileRecordToJson(file));
	}

	JSONObject data;
	data.Set("change", ChangeRecordToJson(description.Change));
	data.Set("files", JSONValue(std::move(files)));

	return JSONValue(std::move(data));
}

/// A unified diff of one file: by default the local file against its opened base or have revision, or with change the
/// revision before it against that change's, as diff File@before -Against @change compares them old to new.
ClientResult<JSONValue> DiffWorkspaceFile(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const String path = context.Arg("path").ToString();
	const uint64 change = context.Arg("change").ToUInt64(0);
	Array<String> paths;
	String against;

	if (change > 1)
	{
		paths.PushBack(Format("{}@{}", path, change - 1));
		against = Format("@{}", change);
	}
	else
	{
		paths.PushBack(path);
	}

	DiffOptions options;
	options.Paths = AsSpan(paths);
	options.Against = against.View();
	options.ContextLines = context.Arg("context").ToUInt32(3);
	options.pTasks = &context.pRuntime->GetTasks();

	String text;
	bool truncated = false;
	const auto sink = [&](StringView part) -> Result<> {
		if (text.Size() + part.Size() > kMaxTextBytes)
		{
			truncated = true;

			return {};
		}

		text.Append(part);

		return {};
	};

	CR_TRY_ASSIGN(
		const DiffFilesResult result,
		context.pSession->WithConnection<DiffFilesResult>([&](Connection& connection) {
			text.Clear();

			return DiffFiles(workspace, connection, options, sink);
		}));

	JSONArray files;

	for (const DiffedFile& file : result.Files)
	{
		JSONObject object;
		object.Set("path", JSONValue(file.StreamPath.View()));
		object.Set("baseLabel", JSONValue(file.BaseLabel.View()));
		object.Set("otherLabel", JSONValue(file.OtherLabel.View()));
		object.Set("binary", JSONValue(file.bBinary));
		object.Set("differs", JSONValue(file.bDiffers));
		object.Set("baseSize", JSONValue(file.BaseSize));
		object.Set("otherSize", JSONValue(file.OtherSize));
		files.PushBack(JSONValue(std::move(object)));
	}

	JSONObject data;
	data.Set("files", JSONValue(std::move(files)));
	data.Set("text", JSONValue(std::move(text)));
	data.Set("truncated", JSONValue(truncated));

	return JSONValue(std::move(data));
}

/// One revision's content: as text when it is a Text file, up to kMaxTextBytes, or every byte of it written to the
/// local file "to" names, which is how a preview gets an image or a model. "change" names the revision; without it,
/// "head" reads the stream's newest and otherwise the workspace's #have.
ClientResult<JSONValue> PrintWorkspaceFile(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const String path = context.Arg("path").ToString();
	const uint64 change = context.Arg("change").ToUInt64(0);
	const bool head = context.Arg("head").ToBool(false);
	const String to = context.Arg("to").ToString();
	const String spec = change > 0 ? Format("{}@{}", path, change) : Format("{}#{}", path, head ? "head" : "have");

	String text;
	uint64 total = 0;
	File output;
	const auto sink = [&](ConstByteView bytes) -> Result<> {
		total += bytes.Size();

		if (!to.IsEmpty())
		{
			if (!output.IsFileOpen())
			{
				CR_TRY(output.Open(to.View(), File::EModType::Write, File::EDataType::Binary));
			}

			return output.WriteRaw(bytes.Data(), bytes.Size());
		}

		if (text.Size() + bytes.Size() <= kMaxTextBytes)
		{
			text.Append(StringView(reinterpret_cast<const char*>(bytes.Data()), bytes.Size()));
		}

		return {};
	};

	CR_TRY_ASSIGN(
		const PrintedFile printed,
		context.pSession->WithConnection<PrintedFile>([&](Connection& connection) {
			text.Clear();
			total = 0;

			// A second try writes the file from its start again.
			if (output.IsFileOpen())
			{
				static_cast<void>(output.Close());
			}

			return PrintFile(&workspace, connection, spec.View(), StringView(), nullptr, sink);
		}));

	if (!to.IsEmpty())
	{
		// An empty revision never reached the sink, but the caller still expects the file.
		if (!output.IsFileOpen())
		{
			CR_TRY(output.Open(to.View(), File::EModType::Write, File::EDataType::Binary));
		}

		CR_TRY(output.Close());
	}

	const bool is_text = printed.File.Type.Base == EFileTypeBase::Text;

	JSONObject data;
	data.Set("file", FileRecordToJson(printed.File));
	data.Set("text", JSONValue(is_text && to.IsEmpty() ? std::move(text) : String()));
	data.Set("binary", JSONValue(!is_text));
	data.Set("size", JSONValue(total));
	data.Set("truncated", JSONValue(is_text && to.IsEmpty() && total > kMaxTextBytes));
	data.Set("saved", JSONValue(to.IsEmpty() ? String() : to));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> SyncWorkspace(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	const uint64 change = context.Arg("change").ToUInt64(0);
	SyncOptions options;
	options.Paths = AsSpan(paths);
	options.bForce = context.Arg("force").ToBool(false);
	options.bPreview = context.Arg("preview").ToBool(false);
	options.bAllowMassDelete = context.Arg("allowMassDelete").ToBool(false);
	options.Transfer = MakeTransfer(context);
	CR_TRY_ASSIGN(const uint64 had, workspace.GetHaveList().Count());

	if (change > 0)
	{
		options.Target = ChangeId(change);
	}

	size_t last_reported = 0;
	options.OnFilePlaced = [&](size_t placed, size_t total) -> Result<> {
		const size_t step = total > 200 ? total / 100 : 1;

		if (placed == total || placed >= last_reported + step)
		{
			last_reported = placed;
			JSONObject progress;
			progress.Set("done", JSONValue(placed));
			progress.Set("total", JSONValue(total));
			progress.Set("text", JSONValue(Format("Placed {} of {} files", placed, total)));
			context.Progress(std::move(progress));
		}

		if (context.IsCancelled())
		{
			return MakeCancelledError();
		}

		return {};
	};

	CR_TRY_ASSIGN(
		const SyncFilesResult result,
		context.pSession->WithConnection<SyncFilesResult>([&](Connection& connection) {
			return SyncFiles(workspace, connection, nullptr, options);
		}));
	context.AddLines(Cli::DescribeSyncResult(result));

	return SyncResultToJson(result, had);
}

StringView GetStageWord(ESubmitStage stage)
{
	switch (stage)
	{
	case ESubmitStage::Chunked:
		return "chunked";
	case ESubmitStage::Begun:
		return "begun";
	case ESubmitStage::Uploaded:
		return "uploaded";
	case ESubmitStage::Committed:
		return "committed";
	}

	return "unknown";
}

ClientResult<JSONValue> SubmitWorkspace(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	SubmitOptions options;
	options.Description = context.Arg("description").ToString();
	options.Change = change;
	options.bKeepUnchanged = context.Arg("keepUnchanged").ToBool(false);
	options.Transfer = MakeTransfer(context);
	options.OnStage = [&](ESubmitStage stage, const SubmitChangeResult& progress) -> ClientResult<> {
		JSONObject event;
		event.Set("stage", JSONValue(GetStageWord(stage)));
		event.Set("files", JSONValue(progress.Files.Size()));
		event.Set("missing", JSONValue(progress.MissingChunks));
		event.Set("sent", JSONValue(progress.Upload.ChunksSent));
		context.Progress(std::move(event));

		if (stage != ESubmitStage::Committed && context.IsCancelled())
		{
			return MakeCancelledError();
		}

		return {};
	};

	ClientResult<SubmitChangeResult> submitted =
		context.pSession->WithConnection<SubmitChangeResult>([&](Connection& connection) {
			return SubmitChange(workspace, connection, options);
		});

	if (!submitted)
	{
		if (submitted.error().IsFromServer())
		{
			return ExplainSubmitRefusal(submitted.error());
		}

		return std::unexpected(std::move(submitted.error()));
	}

	context.AddLines(Cli::DescribeSubmitResult(*submitted));

	return SubmitResultToJson(*submitted);
}

ClientResult<JSONValue> CheckoutWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	CheckoutOptions options;
	options.Paths = AsSpan(paths);
	options.Change = change;
	options.bSyncFirst = context.Arg("syncFirst").ToBool(false);
	options.Transfer = MakeTransfer(context);
	CR_TRY_ASSIGN(
		const CheckoutResult result,
		context.pSession->WithConnection<CheckoutResult>([&](Connection& connection) {
			return CheckoutFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeCheckoutResult(result));

	return OpeningCountsToJson(
		result.Opened.Size(),
		Span<const OpenedRecord>(result.Refused.Data(), result.Refused.Size()),
		result.Skipped.Size());
}

ClientResult<JSONValue> AddWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	AddFilesOptions options;
	options.Paths = AsSpan(paths);
	CR_TRY_ASSIGN(
		const AddFilesResult result,
		context.pSession->WithConnection<AddFilesResult>([&](Connection& connection) {
			return AddFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeAddResult(result));

	return OpeningCountsToJson(result.Added.Size(), Span<const OpenedRecord>(), result.Skipped.Size());
}

ClientResult<JSONValue> DeleteWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	DeleteOptions options;
	options.Paths = AsSpan(paths);
	options.Change = change;
	CR_TRY_ASSIGN(
		const OpeningResult result,
		context.pSession->WithConnection<OpeningResult>([&](Connection& connection) {
			return DeleteFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeOpeningResult(result));

	return OpeningCountsToJson(
		result.Opened.Size(),
		Span<const OpenedRecord>(result.Refused.Data(), result.Refused.Size()),
		result.Skipped.Size());
}

ClientResult<JSONValue> RevertWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	RevertOptions options;
	options.Paths = AsSpan(paths);
	options.bOnlyUnchanged = context.Arg("unchanged").ToBool(false);
	options.Transfer = MakeTransfer(context);

	if (!context.Arg("change").IsNullOrUndefined())
	{
		CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
		options.Change = change;
	}

	CR_TRY_ASSIGN(
		const RevertFilesResult result,
		context.pSession->WithConnection<RevertFilesResult>([&](Connection& connection) {
			return RevertFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeRevertFilesResult(result));

	JSONObject data;
	data.Set("reverted", JSONValue(result.Reverted.Size()));
	data.Set("skipped", JSONValue(result.Skipped.Size()));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> LockWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(
		const LockFilesResult result,
		context.pSession->WithConnection<LockFilesResult>([&](Connection& connection) {
			return LockFiles(workspace, connection, AsSpan(paths), StringView());
		}));
	context.AddLines(Cli::DescribeLockResult(result));

	return OpeningCountsToJson(
		result.Locked.Size(),
		Span<const OpenedRecord>(result.Refused.Data(), result.Refused.Size()),
		0);
}

ClientResult<JSONValue> UnlockWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	const bool force = context.Arg("force").ToBool(false);
	CR_TRY_ASSIGN(
		const UnlockFilesResult result,
		context.pSession->WithConnection<UnlockFilesResult>([&](Connection& connection) {
			return UnlockFiles(workspace, connection, AsSpan(paths), StringView(), force);
		}));
	context.AddLines(Cli::DescribeUnlockResult(result));

	JSONObject data;
	data.Set("unlocked", JSONValue(result.Unlocked.Size()));
	data.Set("broken", JSONValue(result.Broken.Size()));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> ReconcileWorkspace(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	ReconcileOptions options;
	options.Paths = AsSpan(paths);
	options.bPreview = context.Arg("preview").ToBool(false);
	options.Change = change;
	options.pTasks = &context.pRuntime->GetTasks();
	CR_TRY_ASSIGN(
		const ReconcileResult result,
		context.pSession->WithConnection<ReconcileResult>([&](Connection& connection) {
			return ReconcileFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeReconcileResult(result));

	return ReconcileResultToJson(result);
}

ClientResult<JSONValue> ResolveWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	const String mode = context.Arg("mode").ToString();
	const String merge_tool = context.Arg("mergeTool").ToString();
	ResolveOptions options;
	options.Paths = AsSpan(paths);

	if (mode == "tool")
	{
		options.Mode = EResolveMode::Tool;
		options.MergeTool = merge_tool.View();
	}
	else if (mode == "theirs")
	{
		options.Mode = EResolveMode::Theirs;
	}
	else if (mode == "yours")
	{
		options.Mode = EResolveMode::Yours;
	}
	else if (mode == "markers")
	{
		options.Mode = EResolveMode::Markers;
	}

	CR_TRY_ASSIGN(
		const ResolveFilesResult result,
		context.pSession->WithConnection<ResolveFilesResult>([&](Connection& connection) {
			return ResolveFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeResolveResult(result));

	return ResolveResultToJson(result);
}

ClientResult<JSONValue> MoveWorkspaceFile(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const String source = context.Arg("source").ToString();
	const String target = context.Arg("target").ToString();
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	MoveOptions options;
	options.Source = source.View();
	options.Target = target.View();
	options.Change = change;
	CR_TRY_ASSIGN(
		const MoveResult result,
		context.pSession->WithConnection<MoveResult>([&](Connection& connection) {
			return MoveFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeMoveResult(result));

	return OpeningCountsToJson(
		result.Moved.Size(),
		Span<const OpenedRecord>(result.Refused.Data(), result.Refused.Size()),
		result.Skipped.Size());
}

ClientResult<JSONValue> ReopenWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	ReopenOptions options;
	options.Paths = AsSpan(paths);
	options.Change = change;
	CR_TRY_ASSIGN(
		const OpeningResult result,
		context.pSession->WithConnection<OpeningResult>([&](Connection& connection) {
			return ReopenFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeOpeningResult(result));

	return OpeningCountsToJson(
		result.Opened.Size(),
		Span<const OpenedRecord>(result.Refused.Data(), result.Refused.Size()),
		result.Skipped.Size());
}

ClientResult<JSONValue> CreateChange(OperationContext& context)
{
	const String description = context.Arg("description").ToString();
	CR_TRY_ASSIGN(
		const PendingChangeRecord record,
		context.pSession->WithConnection<PendingChangeRecord>([&](Connection& connection) {
			return CreatePendingChange(connection, description.View());
		}));
	context.Lines.PushBack(Cli::OutputLine{String("change"), FormatPendingChangeId(record.Change), String("created")});

	return PendingChangeToJson(record);
}

ClientResult<JSONValue> EditChange(OperationContext& context)
{
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	const String description = context.Arg("description").ToString();
	CR_TRY_ASSIGN(
		const PendingChangeRecord record,
		context.pSession->WithConnection<PendingChangeRecord>([&](Connection& connection) {
			return UpdatePendingChange(connection, change, description.View());
		}));
	context.Lines.PushBack(Cli::OutputLine{String("change"), FormatPendingChangeId(record.Change), String("updated")});

	return PendingChangeToJson(record);
}

ClientResult<JSONValue> DeleteChange(OperationContext& context)
{
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	CR_TRY_ASSIGN(
		const bool deleted,
		context.pSession->WithConnection<bool>([&](Connection& connection) {
			return DeletePendingChange(connection, change);
		}));
	context.Lines.PushBack(
		Cli::OutputLine{String("change"), FormatPendingChangeId(change), String(deleted ? "deleted" : "already gone")});

	JSONObject data;
	data.Set("deleted", JSONValue(deleted));

	return JSONValue(std::move(data));
}

/// The stream's files at head, the depot tree, each with the change this workspace has it at, or 0 when it has none.
ClientResult<JSONValue> ListDepotFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	StreamFilesOptions options;
	options.Paths = AsSpan(paths);
	CR_TRY_ASSIGN(
		const StreamFiles listing,
		context.pSession->WithConnection<StreamFiles>([&](Connection& connection) {
			return ListStreamFiles(workspace, connection, options);
		}));

	HashMap<String, ChangeId> have;
	Result<> walked = workspace.GetHaveList().ForEach([&](const HaveRow& row) -> Result<> {
		have.Insert(row.FoldedPath, row.Change);

		return {};
	});

	if (!walked)
	{
		return RemoteError(std::move(walked.error()));
	}

	JSONArray files;
	files.Reserve(listing.Files.Size());

	for (const FileRecord& file : listing.Files)
	{
		const auto found = have.Find(FoldPathCase(file.StreamPath.View()));
		JSONObject object;
		object.Set("path", JSONValue(file.StreamPath.View()));
		object.Set("change", JSONValue(static_cast<uint64>(file.Change)));
		object.Set("action", JSONValue(ActionWord(file.Action)));
		object.Set("type", FileTypeToJson(file.Type));
		object.Set("size", JSONValue(file.Size));
		object.Set("have", JSONValue(found != have.end() ? static_cast<uint64>(found->Value) : uint64(0)));
		files.PushBack(JSONValue(std::move(object)));
	}

	JSONObject data;
	data.Set("change", JSONValue(static_cast<uint64>(listing.Change)));
	data.Set("stream", JSONValue(workspace.GetConfig().Stream.View()));
	data.Set("files", JSONValue(std::move(files)));
	data.Set("had", JSONValue(static_cast<uint64>(have.Size())));

	return JSONValue(std::move(data));
}

/// Who has what opened and locked: this workspace's files, or with all every workspace's in the stream.
ClientResult<JSONValue> ListWorkspaceOpened(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	ListOpenedOptions options;
	options.bAllWorkspaces = context.Arg("all").ToBool(true);
	CR_TRY_ASSIGN(
		const Array<OpenedRecord> records,
		context.pSession->WithConnection<Array<OpenedRecord>>([&](Connection& connection) {
			return ListOpenedFiles(workspace, connection, options);
		}));

	JSONObject data;
	data.Set("files", OpenedRecordsToJson(Span<const OpenedRecord>(records.Data(), records.Size())));

	return JSONValue(std::move(data));
}

constexpr OperationEntry kWorkspaceOperations[] = {
	{"ws.info", ESessionKind::Workspace, &GetInfo},
	{"ws.status", ESessionKind::Workspace, &GetWorkspaceStatus},
	{"ws.log", ESessionKind::Workspace, &GetWorkspaceLog},
	{"ws.describe", ESessionKind::Workspace, &DescribeWorkspaceChange},
	{"ws.diff", ESessionKind::Workspace, &DiffWorkspaceFile},
	{"ws.print", ESessionKind::Workspace, &PrintWorkspaceFile},
	{"ws.sync", ESessionKind::Workspace, &SyncWorkspace},
	{"ws.submit", ESessionKind::Workspace, &SubmitWorkspace},
	{"ws.checkout", ESessionKind::Workspace, &CheckoutWorkspaceFiles},
	{"ws.add", ESessionKind::Workspace, &AddWorkspaceFiles},
	{"ws.delete", ESessionKind::Workspace, &DeleteWorkspaceFiles},
	{"ws.revert", ESessionKind::Workspace, &RevertWorkspaceFiles},
	{"ws.lock", ESessionKind::Workspace, &LockWorkspaceFiles},
	{"ws.unlock", ESessionKind::Workspace, &UnlockWorkspaceFiles},
	{"ws.reconcile", ESessionKind::Workspace, &ReconcileWorkspace},
	{"ws.resolve", ESessionKind::Workspace, &ResolveWorkspaceFiles},
	{"ws.move", ESessionKind::Workspace, &MoveWorkspaceFile},
	{"ws.reopen", ESessionKind::Workspace, &ReopenWorkspaceFiles},
	{"ws.change.new", ESessionKind::Workspace, &CreateChange},
	{"ws.change.edit", ESessionKind::Workspace, &EditChange},
	{"ws.change.delete", ESessionKind::Workspace, &DeleteChange},
	{"ws.opened", ESessionKind::Workspace, &ListWorkspaceOpened},
	{"ws.depot", ESessionKind::Workspace, &ListDepotFiles},
};

} // namespace

Span<const OperationEntry> GetWorkspaceOperations()
{
	return Span<const OperationEntry>(kWorkspaceOperations, std::size(kWorkspaceOperations));
}

} // namespace CR::Loaf
