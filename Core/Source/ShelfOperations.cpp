#include "LoafJson.hpp"
#include "LoafOperations.hpp"
#include "LoafRuntime.hpp"

#include <Core/Format.hpp>
#include <Core/IO/FileSystem.hpp>
#include <Core/Utilities/UUID.hpp>
#include <Crumb/Client/PendingChanges.hpp>
#include <Crumb/Client/Shelves.hpp>
#include <Crumb/Client/Workspace/HaveList.hpp>
#include <Crumb/Client/Workspace/StoredFormReader.hpp>
#include <Crumb/Client/Workspace/Workspace.hpp>
#include <Crumb/Common/Depot/DepotPath.hpp>
#include <Crumb/Common/Protocol/WireLimits.hpp>

#include <algorithm>

namespace CR::Loaf {

namespace {

/// Reads the args' numbered pending change, which names a shelf.
ClientResult<PendingChangeId> ReadShelf(OperationContext& context)
{
	CR_TRY_ASSIGN(const PendingChangeId shelf, ReadPendingChange(context, "shelf"));

	if (shelf == kDefaultPendingChange)
	{
		return RemoteError(Error(String("Name the shelf, a numbered pending change such as p31")));
	}

	return shelf;
}

/// A shelf, and whose it is: "mine" when the logged-in user owns it, and "here" when its change is this workspace's.
JSONValue MakeShelf(OperationContext& context, const ShelfRecord& shelf)
{
	JSONValue value = ShelfToJson(shelf);
	value.AsObject().Set("mine", JSONValue(shelf.OwnerName == context.pSession->GetUserName()));
	value.AsObject().Set("here", JSONValue(shelf.WorkspaceName == GetWorkspace(context).GetConfig().Name));

	return value;
}

/// Everyone's shelves in the workspace's stream, the newest first.
ClientResult<JSONValue> ListStreamShelves(OperationContext& context)
{
	ListShelvesOptions options;
	options.Stream = GetWorkspace(context).GetConfig().Stream;
	CR_TRY_ASSIGN(
		const Array<ShelfRecord> shelves,
		context.pSession->WithConnection<Array<ShelfRecord>>([&](Connection& connection) {
			return ListShelves(connection, options);
		}));
	JSONArray list;
	list.Reserve(shelves.Size());

	for (const ShelfRecord& shelf : shelves)
	{
		list.PushBack(MakeShelf(context, shelf));
	}

	JSONObject data;
	data.Set("shelves", JSONValue(std::move(list)));

	return JSONValue(std::move(data));
}

/// One shelf and its files.
ClientResult<JSONValue> DescribeOneShelf(OperationContext& context)
{
	CR_TRY_ASSIGN(const PendingChangeId shelf, ReadShelf(context));
	CR_TRY_ASSIGN(
		const ShelfDescription description,
		context.pSession->WithConnection<ShelfDescription>([&](Connection& connection) {
			return DescribeShelf(connection, shelf);
		}));
	JSONArray files;
	files.Reserve(description.Files.Size());

	for (const ShelvedFileRecord& file : description.Files)
	{
		files.PushBack(ShelvedFileToJson(file));
	}

	JSONObject data;
	data.Set("shelf", MakeShelf(context, description.Shelf));
	data.Set("files", JSONValue(std::move(files)));

	return JSONValue(std::move(data));
}

/// Stores a pending change's opened files, or those of "paths", on its shelf. Files of the default change move to a new
/// change with "description" first. With "revert" they are reverted here once they are stored.
ClientResult<JSONValue> ShelveWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));
	ShelveOptions options;
	options.Paths = AsSpan(paths);
	options.Change = change;
	options.Description = context.Arg("description").ToString();
	options.bRevert = context.Arg("revert").ToBool(false);
	options.Transfer = MakeTransfer(context);
	CR_TRY_ASSIGN(
		const ShelveResult result,
		context.pSession->WithConnection<ShelveResult>([&](Connection& connection) {
			return ShelveFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeShelveResult(result));

	JSONObject data;
	data.Set("shelf", JSONValue(FormatPendingChangeId(result.Change)));
	data.Set("created", JSONValue(result.bCreatedPendingChange));
	data.Set("shelved", JSONValue(result.Files.Size()));
	data.Set("reverted", JSONValue(result.Reverted.Size()));
	data.Set("upload", UploadToJson(result.Upload));

	return JSONValue(std::move(data));
}

/// What forcing a file that unshelve refused would do, by the rules of Crumb's Shelving.md, so the front end can say so
/// before it asks:
/// - "resolve" : the opened text file stays, and needs resolve against the shelf's copy
/// - "replace" : the shelf's copy takes the place of the opened file, whose edits are lost
/// - "discard" : the shelf's copy is opened over newer revisions, which submitting it undoes
/// - "" : it would be refused again
ClientResult<StringView> GetForceEffect(Workspace& workspace, const UnshelveFileResult& refused)
{
	const OpenedRecord& shelved = refused.Opened;

	if (shelved.Refusal == EErrorCode::OutOfDate)
	{
		// The server says the head only when it is one to go over; a deleted file has none.
		return shelved.HeadChange != ChangeId(0) ? StringView("discard") : StringView();
	}

	if (shelved.Refusal != EErrorCode::AlreadyExists)
	{
		return StringView();
	}

	CR_TRY_ASSIGN(const Optional<OpenedRow> opened, workspace.GetHaveList().FindOpened(shelved.StreamPath.View()));

	if (!opened.HasValue())
	{
		return StringView();
	}

	const bool text = opened->Type.Base == EFileTypeBase::Text && shelved.Type.Base == EFileTypeBase::Text;
	const bool opened_moves = opened->Action == EFileAction::MoveAdd || opened->Action == EFileAction::MoveDelete;
	const bool shelved_moves = shelved.Action == EFileAction::MoveAdd || shelved.Action == EFileAction::MoveDelete;

	if (opened_moves || shelved_moves)
	{
		const bool same = opened->Action == shelved.Action &&
			FoldPathCase(opened->MoveSource.View()) == FoldPathCase(shelved.MoveSource.View()) &&
			FoldPathCase(opened->MoveTarget.View()) == FoldPathCase(shelved.MoveTarget.View());

		return !same ? StringView() : text ? StringView("resolve") : StringView("replace");
	}

	if ((opened->Action == EFileAction::Add) != (shelved.Action == EFileAction::Add))
	{
		return StringView();
	}

	return text && opened->Action == shelved.Action && !IsRemovingAction(shelved.Action) ? StringView("resolve") : StringView("replace");
}

/// Why unshelve refused a file.
String DescribeUnshelveRefusal(const UnshelveFileResult& refused)
{
	if (refused.RefusalDetail.IsEmpty())
	{
		return Cli::DescribeRefusal(refused.Opened);
	}

	String detail = refused.RefusalDetail;

	for (size_t index = 0; index < refused.ChangesBetween.Size(); ++index)
	{
		detail.Append(Format("{}@{}", index == 0 ? ": " : ", ", refused.ChangesBetween[index]).View());
	}

	return detail;
}

/// Whether opening a shelf's file here would lose what is on disk: an edit nothing has opened, or a file the workspace
/// doesn't have from the depot. One that is the shelf's copy already is safe, as an added file is that was reverted.
Result<bool> IsInTheWay(Workspace& workspace, const ShelvedFileRecord& shelved)
{
	const StringView path = shelved.StreamPath.View();
	CR_TRY_ASSIGN(const Optional<OpenedRow> opened, workspace.GetHaveList().FindOpened(path));

	if (opened.HasValue())
	{
		// Unshelve refuses an opened file by itself.
		return false;
	}

	CR_TRY_ASSIGN(const String local, workspace.ToLocalPath(path));

	if (!FileExists(local.View()))
	{
		return false;
	}

	CR_TRY_ASSIGN(const Optional<HaveRow> have, workspace.GetHaveList().Find(path));

	if (have.HasValue())
	{
		CR_TRY_ASSIGN(const uint64 size, GetFileSize(local.View()));
		CR_TRY_ASSIGN(const int64 write_time, GetWriteTime(local.View()));

		if (size == have->Size && write_time == have->WriteTime)
		{
			return false;
		}

		const Result<StoredFormHash> hashed = HashStoredForm(local.View(), have->Type);

		if (hashed && hashed->Id == have->ContentId)
		{
			return false;
		}
	}

	if (IsRemovingAction(shelved.Action))
	{
		return true;
	}

	const Result<StoredFormHash> hashed = HashStoredForm(local.View(), shelved.Type);

	return !hashed || hashed->Id != shelved.ContentId;
}

/// The files on disk that opening a shelf's files would lose, which Crumb replaces without a word.
ClientResult<JSONArray> FindInTheWay(OperationContext& context, PendingChangeId shelf, Span<const String> paths)
{
	Workspace& workspace = GetWorkspace(context);
	Array<String> patterns;

	if (!paths.IsEmpty())
	{
		CR_TRY_ASSIGN(patterns, ResolvePathPatterns(workspace, paths, StringView()));
	}

	JSONArray found;

	for (size_t start = 0; start == 0 || start < patterns.Size(); start += kMaxPatternsPerRequest)
	{
		const size_t count = std::min(patterns.Size() - start, static_cast<size_t>(kMaxPatternsPerRequest));
		CR_TRY_ASSIGN(
			const ShelfDescription description,
			context.pSession->WithConnection<ShelfDescription>([&](Connection& connection) {
				return DescribeShelf(connection, shelf, Span<const String>(patterns.Data() + start, count));
			}));

		for (const ShelvedFileRecord& file : description.Files)
		{
			CR_TRY_ASSIGN(const bool in_the_way, IsInTheWay(workspace, file));

			if (in_the_way)
			{
				found.PushBack(JSONValue(file.StreamPath.View()));
			}
		}
	}

	return found;
}

/// Opens a shelf's files, or those of "paths", in a pending change of this workspace, with the shelf's content. When
/// that would lose files on disk nothing has opened, it opens none and says which in "inTheWay", unless "overwrite".
ClientResult<JSONValue> UnshelveWorkspaceFiles(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const PendingChangeId shelf, ReadShelf(context));
	CR_TRY_ASSIGN(const PendingChangeId change, ReadPendingChange(context));

	if (!context.Arg("overwrite").ToBool(false))
	{
		CR_TRY_ASSIGN(JSONArray in_the_way, FindInTheWay(context, shelf, AsSpan(paths)));

		if (!in_the_way.IsEmpty())
		{
			JSONObject data;
			data.Set("inTheWay", JSONValue(std::move(in_the_way)));

			return JSONValue(std::move(data));
		}
	}

	UnshelveOptions options;
	options.ShelfChange = shelf;
	options.TargetChange = change;
	options.Paths = AsSpan(paths);
	options.bForce = context.Arg("force").ToBool(false);
	options.Transfer = MakeTransfer(context);
	CR_TRY_ASSIGN(
		const UnshelveResult result,
		context.pSession->WithConnection<UnshelveResult>([&](Connection& connection) {
			return UnshelveFiles(workspace, connection, options);
		}));
	context.AddLines(Cli::DescribeUnshelveResult(result));

	JSONArray refused;
	size_t opened = 0;
	size_t resolve = 0;

	for (const UnshelveFileResult& file : result.Files)
	{
		if (file.Outcome != EUnshelveOutcome::Refused)
		{
			++opened;
			resolve += file.Opened.bNeedsResolve && !IsRemovingAction(file.Opened.Action) ? 1 : 0;

			continue;
		}

		CR_TRY_ASSIGN(const StringView force, GetForceEffect(workspace, file));
		JSONObject object;
		object.Set("path", JSONValue(file.Opened.StreamPath.View()));
		object.Set("detail", JSONValue(DescribeUnshelveRefusal(file)));
		object.Set("force", JSONValue(force));
		refused.PushBack(JSONValue(std::move(object)));
	}

	JSONObject data;
	data.Set("opened", JSONValue(opened));
	data.Set("needsResolve", JSONValue(resolve));
	data.Set("refused", JSONValue(std::move(refused)));

	return JSONValue(std::move(data));
}

/// Deletes a shelf, or takes the files of "paths" off it. The pending change it belongs to stays.
ClientResult<JSONValue> DeleteOneShelf(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const Array<String> paths = ReadStrings(context.Arg("paths"));
	CR_TRY_ASSIGN(const PendingChangeId shelf, ReadShelf(context));
	Array<String> patterns;

	if (!paths.IsEmpty())
	{
		CR_TRY_ASSIGN(patterns, ResolvePathPatterns(workspace, AsSpan(paths), StringView()));
	}

	DeleteShelfResult total;

	for (size_t start = 0; start == 0 || start < patterns.Size(); start += kMaxPatternsPerRequest)
	{
		const size_t count = std::min(patterns.Size() - start, static_cast<size_t>(kMaxPatternsPerRequest));
		CR_TRY_ASSIGN(
			const DeleteShelfResult result,
			context.pSession->WithConnection<DeleteShelfResult>([&](Connection& connection) {
				return DeleteShelf(connection, shelf, Span<const String>(patterns.Data() + start, count));
			}));
		total.bDeleted = total.bDeleted || result.bDeleted;
		total.FilesRemoved += result.FilesRemoved;
		total.FilesRemaining = result.FilesRemaining;
	}

	context.AddLines(Cli::DescribeDeleteShelfResult(shelf, total));

	JSONObject data;
	data.Set("deleted", JSONValue(total.bDeleted));
	data.Set("removed", JSONValue(total.FilesRemoved));
	data.Set("remaining", JSONValue(total.FilesRemaining));

	return JSONValue(std::move(data));
}

/// Submits a shelf's files as they are on the server. No workspace's files are read or changed.
ClientResult<JSONValue> SubmitOneShelf(OperationContext& context)
{
	CR_TRY_ASSIGN(const PendingChangeId shelf, ReadShelf(context));
	SubmitShelfOptions options;
	options.Change = shelf;
	options.Description = context.Arg("description").ToString();

	// One key for every try, so a submit whose answer got lost isn't made twice.
	options.SubmitKey = UUID();
	CR_TRY_ASSIGN(
		const SubmitShelfClientResult result,
		context.pSession->WithConnection<SubmitShelfClientResult>([&](Connection& connection) {
			return SubmitShelf(connection, options);
		}));
	context.AddLines(Cli::DescribeSubmitShelfResult(result));

	JSONObject data;
	data.Set("change", JSONValue(static_cast<uint64>(result.Change)));
	data.Set("count", JSONValue(result.Files.Size()));

	return JSONValue(std::move(data));
}

constexpr OperationEntry kShelfOperations[] = {
	{"ws.shelves", ESessionKind::Workspace, &ListStreamShelves, true},
	{"ws.shelf", ESessionKind::Workspace, &DescribeOneShelf, true},
	{"ws.shelve", ESessionKind::Workspace, &ShelveWorkspaceFiles},
	{"ws.unshelve", ESessionKind::Workspace, &UnshelveWorkspaceFiles},
	{"ws.shelf.delete", ESessionKind::Workspace, &DeleteOneShelf},
	{"ws.shelf.submit", ESessionKind::Workspace, &SubmitOneShelf},
};

} // namespace

Span<const OperationEntry> GetShelfOperations()
{
	return Span<const OperationEntry>(kShelfOperations, std::size(kShelfOperations));
}

} // namespace CR::Loaf
