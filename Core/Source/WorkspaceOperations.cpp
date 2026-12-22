#include "LoafJson.hpp"
#include "LoafOperations.hpp"
#include "LoafRuntime.hpp"

#include <Core/Containers/HashMap.hpp>
#include <Core/Format.hpp>
#include <Core/IO/FileSystem.hpp>
#include <Crumb/Client/AddFiles.hpp>
#include <Crumb/Client/CheckoutFiles.hpp>
#include <Crumb/Client/DeleteFiles.hpp>
#include <Crumb/Client/DiffFiles.hpp>
#include <Crumb/Client/FileLocks.hpp>
#include <Crumb/Client/GetStatus.hpp>
#include <Crumb/Client/History.hpp>
#include <Crumb/Client/ListOpened.hpp>
#include <Crumb/Client/ManageWorkspaces.hpp>
#include <Crumb/Client/MoveFiles.hpp>
#include <Crumb/Client/PendingChanges.hpp>
#include <Crumb/Client/ReconcileFiles.hpp>
#include <Crumb/Client/ResolveFiles.hpp>
#include <Crumb/Client/RevertFiles.hpp>
#include <Crumb/Client/Shelves.hpp>
#include <Crumb/Client/Streams.hpp>
#include <Crumb/Client/SubmitChange.hpp>
#include <Crumb/Client/SyncFiles.hpp>
#include <Crumb/Client/VerifyWorkspace.hpp>
#include <Crumb/Client/Workspace/IgnoreRules.hpp>
#include <Crumb/Client/Workspace/UnicodeNormalization.hpp>
#include <Crumb/Client/Workspace/Workspace.hpp>
#include <Crumb/Common/Depot/DepotPath.hpp>

#include <filesystem>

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

/// Counts of an opening result for the front end's toast.
JSONValue OpeningCountsToJson(size_t opened, Span<const OpenedRecord> refused, size_t skipped)
{
	JSONObject data;
	data.Set("opened", JSONValue(opened));
	data.Set("refused", OpenedRecordsToJson(refused));
	data.Set("skipped", JSONValue(skipped));

	return JSONValue(std::move(data));
}

uint64 MeasureFolderBytes(StringView folder)
{
	std::error_code ec;
	const std::filesystem::path root(std::u8string_view(reinterpret_cast<const char8_t*>(folder.Data()), folder.Size()));
	if (!std::filesystem::exists(root, ec))
	{
		return 0;
	}

	uint64 total = 0;
	for (const std::filesystem::directory_entry& entry : std::filesystem::recursive_directory_iterator(root, ec))
	{
		if (ec)
		{
			break;
		}
		if (entry.is_regular_file(ec))
		{
			total += entry.file_size(ec);
		}
	}

	return total;
}

/// The workspace's config, read from disk, and its have list's base change.
ClientResult<JSONValue> GetInfo(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	CR_TRY_ASSIGN(const ChangeId base, FromLocal(workspace.GetHaveList().GetBaseChange()));
	const WorkspaceConfig& config = workspace.GetConfig();

	JSONArray view;
	view.Reserve(config.View.Lines().Size());
	for (size_t index = 0; index < config.View.Lines().Size(); ++index)
	{
		view.PushBack(JSONValue(config.View.FormatLine(index)));
	}

	JSONArray merge_tools;
	merge_tools.Reserve(config.MergeTools.Size());
	for (const MergeToolEntry& entry : config.MergeTools)
	{
		JSONObject tool;
		tool.Set("pattern", JSONValue(entry.Pattern.View()));
		tool.Set("command", JSONValue(entry.Command.View()));
		merge_tools.PushBack(JSONValue(std::move(tool)));
	}

	JSONObject data;
	data.Set("root", JSONValue(workspace.GetRoot()));
	data.Set("name", JSONValue(config.Name.View()));
	data.Set("server", JSONValue(config.Server.View()));
	data.Set("stream", JSONValue(config.Stream.View()));
	data.Set("baseChange", JSONValue(static_cast<uint64>(base)));
	data.Set("lineEndings", JSONValue(FormatLineEndings(config.LineEndings)));
	data.Set("view", JSONValue(std::move(view)));
	data.Set("ignorePath", JSONValue(workspace.GetIgnorePath()));
	data.Set("cacheBytes", JSONValue(MeasureFolderBytes(workspace.GetCacheFolder().View())));
	data.Set("mergeTools", JSONValue(std::move(merge_tools)));

	return JSONValue(std::move(data));
}

/// A number that changes whenever anything a status shows does, so a caller that has it already needn't be sent it again.
class StatusMark
{
public:
	void Add(StringView text)
	{
		for (const char character : text)
		{
			AddByte(static_cast<uint8>(character));
		}

		AddByte(0xFF);
	}

	void Add(uint64 number)
	{
		for (uint32 shift = 0; shift < 64; shift += 8)
		{
			AddByte(static_cast<uint8>(number >> shift));
		}
	}

	void Add(const WorkspaceFileStatus& file)
	{
		Add(file.StreamPath.View());
		Add(static_cast<uint64>(file.State));
		Add((file.bOnDisk ? 1ull : 0) | (file.bDiffersFromBase ? 2 : 0) | (file.bNeedsResolve ? 4 : 0) | (file.bBadName ? 8 : 0));
		Add(file.Size);
		Add(file.MoveSource.View());
		Add(file.MoveTarget.View());
		Add(file.Have.HasValue() ? static_cast<uint64>(file.Have->Change) : 0);

		if (file.Opened.HasValue())
		{
			const OpenedRow& opened = *file.Opened;
			Add(static_cast<uint64>(opened.Action));
			Add(static_cast<uint64>(opened.BaseChange));
			Add(static_cast<uint64>(opened.PendingChange));
			Add(static_cast<uint64>(opened.HeadChange));
			Add((opened.bLocked ? 1ull : 0) | (opened.bNeedsResolve ? 2 : 0));
			Add(opened.MoveSource.View());
			Add(opened.MoveTarget.View());
			Add(Format("{}", opened.Type).View());
		}
	}

	void Add(const PendingChangeRecord& change)
	{
		Add(static_cast<uint64>(change.Change));
		Add(static_cast<uint64>(change.OpenedCount));
		Add(change.Description.View());
	}

	String ToText() const
	{
		return Format("{}", mHash);
	}

private:
	void AddByte(uint8 byte)
	{
		mHash = (mHash ^ byte) * 1099511628211ull;
	}

	uint64 mHash = 14695981039346656037ull;
};

/// Status of every file, or with all of every file the workspace has, and the numbered pending changes. Works offline
/// from the opened copy when the server can't be reached. With local, the opened copy isn't refreshed from the server
/// first, so the call writes nothing to the workspace's state: what a refresh made by watching that state must do.
/// "seen" is the mark of the status the caller has; when nothing changed since, it is told so in "same" and sent no
/// files.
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
	Array<PendingChangeRecord> pending_changes;

	if (!offline)
	{
		ClientResult<Array<PendingChangeRecord>> pending =
			context.pSession->WithConnection<Array<PendingChangeRecord>>([](Connection& connection) {
				return ListPendingChanges(connection);
			});

		if (pending)
		{
			pending_changes = std::move(*pending);

			for (const PendingChangeRecord& record : pending_changes)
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

	StatusMark mark;
	mark.Add(static_cast<uint64>(options.bIncludeUnchanged));

	for (const WorkspaceFileStatus& file : scan->Files)
	{
		mark.Add(file);
	}

	for (const PendingChangeRecord& change : pending_changes)
	{
		mark.Add(change);
	}

	const String mark_text = mark.ToText();
	const bool same = context.Arg("seen").ToString() == mark_text;
	JSONArray files;

	if (!same)
	{
		files.Reserve(scan->Files.Size());

		for (const WorkspaceFileStatus& file : scan->Files)
		{
			files.PushBack(FileStatusToJson(file));
		}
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
	data.Set("mark", JSONValue(mark_text));
	data.Set("same", JSONValue(same));
	data.Set("onDisk", JSONValue(scan->NumOnDisk));
	data.Set("hashed", JSONValue(scan->NumHashed));
	data.Set("files", JSONValue(std::move(files)));
	data.Set("changes", JSONValue(std::move(changes)));

	return JSONValue(std::move(data));
}

/// Whether a change on disk to any of the paths, below the root, can change what status says: all but those that are
/// ignored and neither are nor hold a file the workspace has or has opened. It lets a build write its files without a
/// scan of the workspace each time.
ClientResult<JSONValue> CheckTouched(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const IgnoreRules rules, FromLocal(IgnoreRules::Load(workspace.GetIgnorePath().View())));
	bool touched = false;

	for (const String& path : paths)
	{
		const String folded = FoldPathCase(NormalizeToNfc(path.View()).View());

		if (rules.IsIgnoredFolded(folded.View()))
		{
			CR_TRY_ASSIGN(touched, FromLocal(workspace.GetHaveList().HasFiles(folded.View())));
		}
		else
		{
			touched = true;
		}

		if (touched)
		{
			break;
		}
	}

	JSONObject data;
	data.Set("touched", JSONValue(touched));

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

ClientResult<JSONValue> SyncWorkspace(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	const uint64 change = context.Arg("change").ToUInt64(0);
	const uint64 revision = context.Arg("revision").ToUInt64(0);
	SyncOptions options;
	options.Paths = AsSpan(paths);
	options.bForce = context.Arg("force").ToBool(false);
	options.bNone = context.Arg("none").ToBool(false);
	options.bKeepLocal = context.Arg("keep").ToBool(false);
	options.bPreview = context.Arg("preview").ToBool(false);
	options.bAllowMassDelete = context.Arg("allowMassDelete").ToBool(false);
	options.Transfer = MakeTransfer(context);
	CR_TRY_ASSIGN(const uint64 had, workspace.GetHaveList().Count());

	if (change > 0)
	{
		options.Target = ChangeId(change);
	}

	if (revision > 0)
	{
		options.TargetRevision = revision;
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
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	AddFilesOptions options;
	options.Paths = AsSpan(paths);
	options.Change = change;

	if (const String type_name = context.Arg("type").ToString(); !type_name.IsEmpty())
	{
		CR_TRY_ASSIGN(options.Type, FromLocal(FileType::Parse(type_name.View())));
	}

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
	options.bKeepLocal = context.Arg("keep").ToBool(false);
	options.bDeleteAdded = context.Arg("deleteAdded").ToBool(false);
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
	JSONValue data = ResolveResultToJson(result);
	JSONArray& files = data.AsObject()["files"].AsArray();

	// A file still to be merged with a shelf's copy says which shelf: Crumb's result only has the revision it will be
	// based on.
	for (size_t index = 0; index < result.Files.Size(); ++index)
	{
		CR_TRY_ASSIGN(
			const Optional<PendingShelfResolve> shelf,
			FromLocal(LoadPendingShelfResolve(workspace, result.Files[index].LocalStreamPath.View())));

		if (shelf.HasValue())
		{
			files[index].AsObject().Set("shelf", JSONValue(FormatPendingChangeId(shelf->ShelfChange)));
		}
	}

	return data;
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
	options.bKeepLocal = context.Arg("keepLocal").ToBool(false);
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
	ReopenOptions options;
	options.Paths = AsSpan(paths);

	if (!context.Arg("change").IsNullOrUndefined() && !context.Arg("change").ToString().IsEmpty())
	{
		CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
		options.Change = change;
	}

	if (const String type_name = context.Arg("type").ToString(); !type_name.IsEmpty())
	{
		CR_TRY_ASSIGN(options.Type, FromLocal(FileType::Parse(type_name.View())));
	}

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
	options.bIncludeDeleted = context.Arg("includeDeleted").ToBool(false);
	options.Stream = context.Arg("stream").ToString();
	CR_TRY_ASSIGN(
		const StreamFiles listing,
		context.pSession->WithConnection<StreamFiles>([&](Connection& connection) {
			return ListStreamFiles(workspace, connection, options);
		}));

	const bool same_stream = options.Stream.IsEmpty() ||
		FoldPathCase(options.Stream.View()) == FoldPathCase(workspace.GetConfig().Stream.View());

	HashMap<String, ChangeId> have;
	if (same_stream)
	{
		Result<> walked = workspace.GetHaveList().ForEach([&](const HaveRow& row) -> Result<> {
			have.Insert(row.FoldedPath, row.Change);

			return {};
		});

		if (!walked)
		{
			return RemoteError(std::move(walked.error()));
		}
	}

	JSONArray files;
	files.Reserve(listing.Files.Size());

	for (const FileRecord& file : listing.Files)
	{
		const auto found = same_stream ? have.Find(FoldPathCase(file.StreamPath.View())) : have.end();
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
	data.Set("stream", JSONValue(options.Stream.IsEmpty() ? workspace.GetConfig().Stream.View() : options.Stream.View()));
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

	JSONArray changes;
	if (ClientResult<Array<PendingChangeRecord>> pending =
			context.pSession->WithConnection<Array<PendingChangeRecord>>([&](Connection& connection) {
				return ListPendingChanges(connection, options.bAllWorkspaces);
			}))
	{
		for (const PendingChangeRecord& change : *pending)
		{
			changes.PushBack(PendingChangeToJson(change));
		}
	}

	JSONObject data;
	data.Set("files", OpenedRecordsToJson(Span<const OpenedRecord>(records.Data(), records.Size())));
	data.Set("changes", JSONValue(std::move(changes)));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> EditSubmittedChange(OperationContext& context)
{
	const uint64 number = context.Arg("change").ToUInt64(0);
	const String description = context.Arg("description").ToString();
	CR_TRY_ASSIGN(
		const ChangeRecord updated,
		context.pSession->WithConnection<ChangeRecord>([&](Connection& connection) {
			return UpdateChangeDescription(connection, ChangeId(number), description.View());
		}));
	context.Lines.PushBack(Cli::OutputLine{
		String("updated"),
		Format("@{}", static_cast<uint64>(updated.Change)),
		Format("'{}'", Cli::FirstLine(updated.Description.View()))});

	return ChangeRecordToJson(updated);
}

ClientResult<JSONValue> UpdateWorkspaceConfig(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	UpdateWorkspaceOptions options;

	if (context.Arg("view").IsArray())
	{
		options.View = ReadStrings(context.Arg("view"));
	}

	if (const String line_endings = context.Arg("lineEndings").ToString(); !line_endings.IsEmpty())
	{
		CR_TRY_ASSIGN(options.LineEndings, FromLocal(ParseLineEndings(line_endings.View())));
	}

	if (const String stream = context.Arg("stream").ToString(); !stream.IsEmpty())
	{
		options.Stream = stream;
	}

	if (const String host = context.Arg("host").ToString(); !host.IsEmpty())
	{
		options.Host = host;
	}

	CR_TRY_ASSIGN(
		const WorkspaceRecord updated,
		context.pSession->WithConnection<WorkspaceRecord>([&](Connection& connection) {
			return UpdateWorkspace(workspace, connection, options);
		}));
	context.Lines.PushBack(Cli::OutputLine{
		String("updated"),
		updated.Spec.Name,
		Format("{} ({} view rule(s))", updated.Spec.Stream, updated.Spec.View.Size())});

	return WorkspaceRecordToJson(updated);
}

ClientResult<JSONValue> ClearWorkspaceCache(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const String cache_folder = workspace.GetCacheFolder();
	std::error_code ec;
	const std::filesystem::path root(
		std::u8string_view(reinterpret_cast<const char8_t*>(cache_folder.Data()), cache_folder.Size()));
	uint64 cleared_bytes = 0;
	uint64 removed_files = 0;

	if (std::filesystem::exists(root, ec))
	{
		for (const std::filesystem::directory_entry& entry : std::filesystem::recursive_directory_iterator(root, ec))
		{
			if (ec)
			{
				break;
			}
			if (entry.is_regular_file(ec))
			{
				cleared_bytes += entry.file_size(ec);
				if (std::filesystem::remove(entry.path(), ec))
				{
					++removed_files;
				}
			}
		}
	}

	context.Lines.PushBack(Cli::OutputLine{
		String("cache"),
		workspace.GetConfig().Name,
		Format("cleared {} file(s) ({})", removed_files, Cli::FormatByteSize(cleared_bytes))});

	JSONObject data;
	data.Set("clearedBytes", JSONValue(cleared_bytes));
	data.Set("removedFiles", JSONValue(removed_files));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> VerifyWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const VerifyWorkspaceResult result, VerifyWorkspace(workspace, AsSpan(paths)));

	JSONArray issues;
	issues.Reserve(result.Issues.Size());
	for (const VerifyIssue& issue : result.Issues)
	{
		JSONObject object;
		object.Set("path", JSONValue(issue.StreamPath.View()));
		object.Set("issue", JSONValue(issue.Issue.View()));
		object.Set("detail", JSONValue(issue.Detail.View()));
		issues.PushBack(JSONValue(std::move(object)));
		context.Lines.PushBack(Cli::OutputLine{issue.Issue, issue.StreamPath, issue.Detail});
	}

	if (result.Issues.IsEmpty())
	{
		context.Lines.PushBack(Cli::OutputLine{
			String("verify"),
			workspace.GetConfig().Name,
			Format("{} file(s) verified clean", result.Checked)});
	}

	JSONObject data;
	data.Set("checked", JSONValue(result.Checked));
	data.Set("issues", JSONValue(std::move(issues)));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> UndoWorkspaceChange(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const uint64 number = context.Arg("change").ToUInt64(0);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const PendingChangeId target_change, ReadPendingChange(context, "targetChange"));

	UndoOptions options;
	options.Change = ChangeId(number);
	options.Paths = AsSpan(paths);
	options.TargetChange = target_change;
	options.Transfer = MakeTransfer(context);

	CR_TRY_ASSIGN(
		const UndoResult result,
		context.pSession->WithConnection<UndoResult>([&](Connection& connection) {
			return UndoChange(workspace, connection, options);
		}));

	JSONArray files;
	files.Reserve(result.Files.Size());
	for (const UndoFileResult& file : result.Files)
	{
		JSONObject object;
		object.Set("path", JSONValue(file.StreamPath.View()));
		object.Set("action", JSONValue(file.Action.View()));
		object.Set("detail", JSONValue(file.Detail.View()));
		object.Set("opened", JSONValue(file.bOpened));
		files.PushBack(JSONValue(std::move(object)));
		context.Lines.PushBack(Cli::OutputLine{file.Action, file.StreamPath, file.Detail});
	}

	JSONObject data;
	data.Set("change", JSONValue(static_cast<uint64>(result.UndoneChange)));
	data.Set("files", JSONValue(std::move(files)));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> AnnotateWorkspaceFile(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const String path = context.Arg("path").ToString();
	const uint64 up_to_raw = context.Arg("upTo").ToUInt64(0);
	const ChangeId up_to = up_to_raw > 0 ? ChangeId(up_to_raw) : kHeadChange;

	CR_TRY_ASSIGN(
		const AnnotateResult result,
		context.pSession->WithConnection<AnnotateResult>([&](Connection& connection) {
			return AnnotateFile(workspace, connection, path.View(), StringView(), up_to);
		}));

	JSONArray lines;
	lines.Reserve(result.Lines.Size());
	for (const AnnotatedLine& line : result.Lines)
	{
		JSONObject object;
		object.Set("line", JSONValue(line.LineNumber));
		object.Set("change", JSONValue(static_cast<uint64>(line.Change)));
		object.Set("user", JSONValue(line.UserName.View()));
		object.Set("time", JSONValue(line.Time));
		object.Set("summary", JSONValue(line.Summary.View()));
		object.Set("text", JSONValue(line.Text.View()));
		lines.PushBack(JSONValue(std::move(object)));
	}

	JSONObject data;
	data.Set("path", JSONValue(result.StreamPath.View()));
	data.Set("atChange", JSONValue(static_cast<uint64>(result.AtChange)));
	data.Set("binary", JSONValue(result.bBinary));
	data.Set("lines", JSONValue(std::move(lines)));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> SwitchWorkspaceStream(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const String stream = context.Arg("stream").ToString();
	const TransferOptions transfer = MakeTransfer(context);
	CR_TRY_ASSIGN(const uint64 had, workspace.GetHaveList().Count());
	CR_TRY_ASSIGN(
		const SyncFilesResult synced,
		context.pSession->WithConnection<SyncFilesResult>([&](Connection& connection) {
			return SwitchStream(workspace, connection, stream.View(), transfer);
		}));
	context.AddLines(Cli::DescribeSyncResult(synced));

	return SyncResultToJson(synced, had);
}

ClientResult<JSONValue> MergeWorkspaceStream(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	StreamMergeOptions options;
	options.SourceStream = context.Arg("source").ToString();
	const uint64 at_change = context.Arg("atChange").ToUInt64(0);
	if (at_change > 0)
	{
		options.AtChange = ChangeId(at_change);
	}
	CR_TRY_ASSIGN(options.TargetChange, ReadPendingChange(context, "change"));
	options.bPreview = context.Arg("preview").ToBool(false);
	options.Transfer = MakeTransfer(context);

	CR_TRY_ASSIGN(
		const StreamMergeResult result,
		context.pSession->WithConnection<StreamMergeResult>([&](Connection& connection) {
			return MergeStream(workspace, connection, options);
		}));

	JSONArray entries;
	entries.Reserve(result.Entries.Size());
	for (const StreamMergeEntry& entry : result.Entries)
	{
		JSONObject object;
		object.Set("path", JSONValue(entry.StreamPath.View()));
		object.Set("action", JSONValue(entry.Action.View()));
		object.Set("sourceChange", JSONValue(static_cast<uint64>(entry.SourceChange)));
		object.Set("targetChange", JSONValue(static_cast<uint64>(entry.TargetChange)));
		object.Set("detail", JSONValue(entry.Detail.View()));
		object.Set("conflict", JSONValue(entry.bConflict));
		object.Set("opened", JSONValue(entry.bOpened));
		entries.PushBack(JSONValue(std::move(object)));
		context.Lines.PushBack(Cli::OutputLine{entry.Action, entry.StreamPath, entry.Detail});
	}

	JSONObject data;
	data.Set("sourceStream", JSONValue(result.SourceStream.View()));
	data.Set("sourceChange", JSONValue(static_cast<uint64>(result.SourceChange)));
	data.Set("preview", JSONValue(result.bPreview));
	data.Set("entries", JSONValue(std::move(entries)));

	return JSONValue(std::move(data));
}

constexpr OperationEntry kWorkspaceOperations[] = {
	{"ws.info", ESessionKind::Workspace, &GetInfo, true},
	{"ws.status", ESessionKind::Workspace, &GetWorkspaceStatus, true},
	{"ws.touched", ESessionKind::Workspace, &CheckTouched, true},
	{"ws.diff", ESessionKind::Workspace, &DiffWorkspaceFile, true},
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
	{"ws.change.editSubmitted", ESessionKind::Workspace, &EditSubmittedChange},
	{"ws.change.delete", ESessionKind::Workspace, &DeleteChange},
	{"ws.opened", ESessionKind::Workspace, &ListWorkspaceOpened, true},
	{"ws.depot", ESessionKind::Workspace, &ListDepotFiles, true},
	{"ws.workspace.update", ESessionKind::Workspace, &UpdateWorkspaceConfig},
	{"ws.cache.clear", ESessionKind::Workspace, &ClearWorkspaceCache},
	{"ws.verify", ESessionKind::Workspace, &VerifyWorkspaceFiles, true},
	{"ws.undo", ESessionKind::Workspace, &UndoWorkspaceChange},
	{"ws.annotate", ESessionKind::Workspace, &AnnotateWorkspaceFile, true},
	{"ws.stream.switch", ESessionKind::Workspace, &SwitchWorkspaceStream},
	{"ws.merge", ESessionKind::Workspace, &MergeWorkspaceStream},
};

} // namespace

Span<const OperationEntry> GetWorkspaceOperations()
{
	return Span<const OperationEntry>(kWorkspaceOperations, std::size(kWorkspaceOperations));
}

} // namespace CR::Loaf
