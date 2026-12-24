#include "LoafJson.hpp"
#include "LoafOperations.hpp"
#include "LoafRuntime.hpp"

#include <Core/Containers/HashMap.hpp>
#include <Core/Containers/HashSet.hpp>
#include <Core/Format.hpp>
#include <Core/IO/File.hpp>
#include <Core/Memory/ByteBuffer.hpp>
#include <Crumb/Client/History.hpp>
#include <Crumb/Client/PendingChanges.hpp>
#include <Crumb/Client/Shelves.hpp>
#include <Crumb/Client/Transfer.hpp>
#include <Crumb/Client/Workspace/Workspace.hpp>
#include <Crumb/Common/Content/ChunkCodec.hpp>
#include <Crumb/Common/Database/Statement.hpp>
#include <Crumb/Common/Depot/DepotPath.hpp>
#include <Crumb/Common/Depot/PathPattern.hpp>
#include <Crumb/Common/Protocol/ContentMessages.hpp>
#include <Crumb/Common/Protocol/HistoryMessages.hpp>

#include <algorithm>

namespace CR::Loaf {

namespace {

/// The largest content an event carries. A larger one goes to a file.
constexpr uint64 kMaxInlineBytes = 8 * kMiB;

/// The most renames a file's history is followed back through.
constexpr size_t kMaxRenames = 32;

/// How many bytes a content's download goes on for before it looks whether it is still wanted.
constexpr uint64 kCancelCheckBytes = 1 * kMiB;

/// Bytes as base64 text, padded, which is how an event's JSON carries a file's content.
String ToBase64(ConstByteView bytes)
{
	constexpr char kDigits[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

	String text;
	text.Reserve((bytes.Size() + 2) / 3 * 4);

	for (size_t start = 0; start < bytes.Size(); start += 3)
	{
		const size_t count = std::min<size_t>(3, bytes.Size() - start);
		uint32 group = 0;

		for (size_t offset = 0; offset < 3; ++offset)
		{
			group = (group << 8) | (offset < count ? static_cast<uint32>(bytes[start + offset]) : 0u);
		}

		text += kDigits[(group >> 18) & 0x3f];
		text += kDigits[(group >> 12) & 0x3f];
		text += count > 1 ? kDigits[(group >> 6) & 0x3f] : '=';
		text += count > 2 ? kDigits[group & 0x3f] : '=';
	}

	return text;
}

/// Whether the workspace has the changes above its base change: the ones sync hasn't brought it to yet.
/// - Base : the change sync last brought the whole view to; the workspace has every change up to it
/// - bHasNewer : the workspace has files from above Base, as after its own submits and syncs of some paths
struct HaveState
{
	ChangeId Base{};
	bool bHasNewer = false;
};

ClientResult<HaveState> ReadHaveState(Workspace& workspace)
{
	HaveState state;
	CR_TRY_ASSIGN(state.Base, workspace.GetHaveList().GetBaseChange());
	CR_TRY_ASSIGN(
		Statement newer,
		workspace.GetHaveList().GetDatabase().Prepare("SELECT 1 FROM Have WHERE Change > ?1 LIMIT 1"));
	CR_TRY(newer.BindId(1, state.Base));
	CR_TRY_ASSIGN(state.bHasNewer, newer.Step());

	return state;
}

/// Says on a change whether the workspace has it. Above the base change that takes the change's files to know for
/// certain when the workspace has any files from there, or submitted the change itself: then "unsure" is set too, for
/// ws.have to answer, and "here" is the likelier answer until it does.
void SetHere(JSONObject& change, const HaveState& state, ChangeId number, bool submitted_here)
{
	const bool above = number > state.Base;
	change.Set("here", JSONValue(!above || submitted_here));

	if (above && (state.bHasNewer || submitted_here))
	{
		change.Set("unsure", JSONValue(true));
	}
}

/// The changes of the stream, or of one folder of it, newest first.
ClientResult<JSONArray> ListStreamChanges(OperationContext& context, StringView folder, ChangeId up_to, uint32 max)
{
	Workspace& workspace = GetWorkspace(context);
	CR_TRY_ASSIGN(const HaveState state, ReadHaveState(workspace));
	ListChangesRequest request;
	request.Stream = workspace.GetConfig().Stream;
	request.UpTo = up_to;
	request.MaxChanges = max;
	request.UserName = context.Arg("user").ToString();
	request.WorkspaceName = context.Arg("workspace").ToString();
	request.DescriptionFilter = context.Arg("filter").ToString();

	if (!folder.IsEmpty())
	{
		request.Patterns.PushBack(Format("{}/...", folder));
	}

	JSONArray changes;
	CR_TRY(context.pSession->WithConnection<size_t>([&](Connection& connection) {
		changes.Clear();

		return connection.RequestStream<ListChangesResponse>(request, [&](ListChangesResponse&& frame) -> Result<> {
			for (const ChangeRecord& record : frame.Changes)
			{
				JSONValue change = ChangeRecordToJson(record);
				SetHere(
					change.AsObject(),
					state,
					record.Change,
					record.WorkspaceName == workspace.GetConfig().Name);
				changes.PushBack(std::move(change));
			}

			return {};
		});
	}));

	return changes;
}

/// Reads one path's revisions, newest first. A path the stream has never had has none.
ClientResult<Array<RevisionRecord>> ReadRevisions(OperationContext& context, StringView path, ChangeId up_to, uint32 max)
{
	FileLogRequest request;
	request.Stream = GetWorkspace(context).GetConfig().Stream;
	request.StreamPath = path;
	request.UpTo = up_to;
	request.MaxRevisions = max;
	Array<RevisionRecord> revisions;
	ClientResult<size_t> read = context.pSession->WithConnection<size_t>([&](Connection& connection) {
		revisions.Clear();

		return connection.RequestStream<FileLogResponse>(request, [&](FileLogResponse&& frame) -> Result<> {
			for (RevisionRecord& revision : frame.Revisions)
			{
				revisions.PushBack(std::move(revision));
			}

			return {};
		});
	});

	if (!read && read.error().Code() != EErrorCode::NotFound)
	{
		return std::unexpected(std::move(read.error()));
	}

	return revisions;
}

/// The last segment of a path, case-folded.
String FoldFileName(StringView path)
{
	const size_t slash = path.FindLast('/');

	return FoldPathCase(slash == kInvalidIndex ? path : path.Substring(slash + 1));
}

/// Where a file came from in the change that moved it to "path". The server's log leaves that out, so it is told from
/// the change: the file moved away in it, and of several, the one with the content the move gave the new path, then the
/// one with its name. Empty when that leaves none or still leaves several.
ClientResult<String> FindMoveSource(OperationContext& context, StringView path, const RevisionRecord& revision)
{
	CR_TRY_ASSIGN(
		const ChangeDescription description,
		context.pSession->WithConnection<ChangeDescription>([&](Connection& connection) {
			return DescribeChange(connection, revision.Change);
		}));
	Array<String> sources;

	for (const FileRecord& file : description.Files)
	{
		if (file.Action == EFileAction::MoveDelete)
		{
			sources.PushBack(file.StreamPath);
		}
	}

	if (sources.Size() > 1 && sources.Size() <= kMaxRevisionQueriesPerRequest)
	{
		ResolveRevisionsRequest request;
		request.Stream = GetWorkspace(context).GetConfig().Stream;

		for (const String& source : sources)
		{
			RevisionQuery& query = request.Queries.EmplaceBack();
			query.StreamPath = source;
			query.AtChange = ChangeId(static_cast<uint64>(revision.Change) - 1);
		}

		CR_TRY_ASSIGN(
			const ResolveRevisionsResponse resolved,
			context.pSession->WithConnection<ResolveRevisionsResponse>([&](Connection& connection) {
				return connection.Request<ResolveRevisionsResponse>(request);
			}));
		Array<String> same;

		for (size_t index = 0; index < sources.Size() && index < resolved.Files.Size(); ++index)
		{
			if (!revision.ContentId.IsZero() && resolved.Files[index].ContentId == revision.ContentId)
			{
				same.PushBack(sources[index]);
			}
		}

		if (!same.IsEmpty())
		{
			sources = std::move(same);
		}
	}

	if (sources.Size() > 1)
	{
		const String name = FoldFileName(path);
		Array<String> named;

		for (const String& source : sources)
		{
			if (FoldFileName(source.View()) == name)
			{
				named.PushBack(source);
			}
		}

		sources = std::move(named);
	}

	return sources.Size() == 1 ? sources[0] : String();
}

/// The changes to one file, newest first, each with the revision it made, followed back through renames: a file that
/// was moved has its history under the name it had before.
ClientResult<JSONArray> ListFileChanges(OperationContext& context, StringView path, ChangeId up_to, uint32 max)
{
	Workspace& workspace = GetWorkspace(context);
	const String& stream = workspace.GetConfig().Stream;
	CR_TRY_ASSIGN(const ChangeId base, workspace.GetHaveList().GetBaseChange());
	CR_TRY_ASSIGN(const Optional<HaveRow> have, workspace.GetHaveList().Find(path));

	struct Entry
	{
		String Path;
		RevisionRecord Revision;
	};

	Array<Entry> entries;
	HashSet<String> seen;
	String name(path);
	ChangeId from = up_to;

	for (size_t renames = 0; renames <= kMaxRenames && seen.Insert(FoldPathCase(name.View())); ++renames)
	{
		CR_TRY_ASSIGN(Array<RevisionRecord> revisions, ReadRevisions(context, name.View(), from, max));
		String source;
		ChangeId source_change{};

		for (size_t index = 0; index < revisions.Size(); ++index)
		{
			RevisionRecord& revision = revisions[index];

			// With a live revision under it, only the case of the name changed, and the older ones are in this list.
			const bool arrived = index + 1 == revisions.Size() || IsRemovingAction(revisions[index + 1].Action);

			if (source.IsEmpty() && revision.Action == EFileAction::MoveAdd && arrived)
			{
				if (!revision.SourcePath.IsEmpty())
				{
					if (const Result<DepotPath> parsed = DepotPath::Parse(revision.SourcePath.View()); parsed &&
					    FoldPathCase(parsed->StreamRoot()) == FoldPathCase(stream.View()))
					{
						source = String(parsed->StreamPath());
						source_change = revision.SourceChange != ChangeId(0)
							? revision.SourceChange
							: ChangeId(static_cast<uint64>(revision.Change) - 1);
					}
				}

				if (source.IsEmpty())
				{
					CR_TRY_ASSIGN(source, FindMoveSource(context, name.View(), revision));
					source_change = ChangeId(static_cast<uint64>(revision.Change) - 1);
				}
			}

			entries.PushBack(Entry{name, std::move(revision)});
		}

		if (source.IsEmpty() || source_change == ChangeId(0) || (max != 0 && revisions.Size() >= max))
		{
			break;
		}

		name = std::move(source);
		from = source_change;
	}

	std::stable_sort(entries.begin(), entries.end(), [](const Entry& left, const Entry& right) {
		return left.Revision.Change > right.Revision.Change;
	});

	// Without a row the workspace either never got the file or no longer has it, as after submitting its delete.
	const bool removed = !have.HasValue() && !entries.IsEmpty() && IsRemovingAction(entries[0].Revision.Action) &&
		entries[0].Revision.WorkspaceName == workspace.GetConfig().Name;
	JSONArray changes;

	for (size_t index = 0; index < entries.Size() && (max == 0 || changes.Size() < max); ++index)
	{
		const auto& [entry_path, revision] = entries[index];

		// One change can have touched both the file and what later took its name.
		if (index > 0 && entries[index - 1].Revision.Change == revision.Change)
		{
			continue;
		}

		ChangeRecord header;
		header.Change = revision.Change;
		header.UserName = revision.UserName;
		header.WorkspaceName = revision.WorkspaceName;
		header.Stream = stream;
		header.Time = revision.Time;
		header.Description = revision.Description;
		FileRecord file;
		file.StreamPath = entry_path;
		file.Change = revision.Change;
		file.Action = revision.Action;
		file.Type = revision.Type;
		file.ContentId = revision.ContentId;
		file.Size = revision.Size;
		JSONValue file_json = FileRecordToJson(file);
		if (!revision.SourcePath.IsEmpty())
		{
			if (const Result<DepotPath> parsed = DepotPath::Parse(revision.SourcePath.View()); parsed &&
			    FoldPathCase(parsed->StreamRoot()) == FoldPathCase(stream.View()))
			{
				file_json.AsObject().Set("moveSource", JSONValue(parsed->StreamPath()));
			}
		}
		JSONValue change = ChangeRecordToJson(header);
		change.AsObject().Set(
			"here",
			JSONValue(removed || revision.Change <= (have.HasValue() ? have->Change : base)));
		change.AsObject().Set("file", std::move(file_json));
		changes.PushBack(std::move(change));
	}

	return changes;
}

/// The stream's changes, newest first: every one, or those that touched "path", a file, or with "folder" anything under
/// it. "max" is the most to list and "upTo" the newest. Each says whether the workspace has it.
ClientResult<JSONValue> ListChanges(OperationContext& context)
{
	const String path = context.Arg("path").ToString();
	const uint32 max = context.Arg("max").ToUInt32(500);
	const uint64 newest = context.Arg("upTo").ToUInt64(0);
	const ChangeId up_to = newest == 0 ? kHeadChange : ChangeId(newest);
	const bool folder = path.IsEmpty() || context.Arg("folder").ToBool(false);
	CR_TRY_ASSIGN(
		JSONArray changes,
		folder ? ListStreamChanges(context, path.View(), up_to, max) : ListFileChanges(context, path.View(), up_to, max));
	JSONObject data;
	data.Set("more", JSONValue(max != 0 && changes.Size() >= max));
	data.Set("changes", JSONValue(std::move(changes)));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> DescribeSubmittedChange(OperationContext& context)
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
		JSONValue file_json = FileRecordToJson(file);
		if (file.Action == EFileAction::MoveAdd && !description.Change.Stream.IsEmpty())
		{
			FileLogRequest log_request;
			log_request.Stream = description.Change.Stream;
			log_request.StreamPath = file.StreamPath;
			log_request.UpTo = change;
			log_request.MaxRevisions = 1;
			String source_path;
			(void)context.pSession->WithConnection<size_t>([&](Connection& connection) {
				source_path.Clear();
				return connection.RequestStream<FileLogResponse>(log_request, [&](FileLogResponse&& frame) -> Result<> {
					if (source_path.IsEmpty() && !frame.Revisions.IsEmpty() && frame.Revisions[0].Change == change &&
					    !frame.Revisions[0].SourcePath.IsEmpty())
					{
						if (const Result<DepotPath> parsed = DepotPath::Parse(frame.Revisions[0].SourcePath.View()); parsed &&
						    FoldPathCase(parsed->StreamRoot()) == FoldPathCase(description.Change.Stream.View()))
						{
							source_path = String(parsed->StreamPath());
						}
					}
					return {};
				});
			});
			if (!source_path.IsEmpty())
			{
				file_json.AsObject().Set("moveSource", JSONValue(source_path.View()));
			}
		}
		files.PushBack(std::move(file_json));
	}

	JSONObject data;
	data.Set("change", ChangeRecordToJson(description.Change));
	data.Set("files", JSONValue(std::move(files)));

	return JSONValue(std::move(data));
}

/// Which of "changes", numbers above the base change given newest first, the workspace has all of, looking only at files
/// under the folder "path" when it is given. A change is here when every file it touched is at it or past it.
ClientResult<JSONValue> CheckChanges(OperationContext& context)
{
	Workspace& workspace = GetWorkspace(context);
	const String folder = FoldPathCase(context.Arg("path").ToString().View());
	const JSONValue& numbers = context.Arg("changes");
	HashSet<String> removed;
	JSONArray here;

	if (!numbers.IsArray())
	{
		return RemoteError(Error(String("Name the changes to check")));
	}

	for (const JSONValue& number : numbers.AsArray())
	{
		const ChangeId change = ChangeId(number.ToUInt64());
		CR_TRY_ASSIGN(
			const ChangeDescription description,
			context.pSession->WithConnection<ChangeDescription>([&](Connection& connection) {
				return DescribeChange(connection, change);
			}));
		bool has_all = true;

		for (const FileRecord& file : description.Files)
		{
			const String folded = FoldPathCase(file.StreamPath.View());
			const bool inside = folder.IsEmpty() ||
				(folded.Size() > folder.Size() && folded.View().StartsWith(folder.View()) && folded[folder.Size()] == '/');

			if (!inside || !workspace.GetConfig().View.IncludesFolded(folded.View()))
			{
				continue;
			}

			CR_TRY_ASSIGN(const Optional<HaveRow> have, workspace.GetHaveList().Find(file.StreamPath.View()));

			if (have.HasValue())
			{
				has_all = has_all && have->Change >= change;
			}
			else if (IsRemovingAction(file.Action))
			{
				// Gone here as well, so what older changes did to it is behind the workspace too.
				removed.Insert(folded);
			}
			else
			{
				has_all = has_all && removed.Contains(folded);
			}
		}

		if (has_all)
		{
			here.PushBack(JSONValue(static_cast<uint64>(change)));
		}
	}

	JSONObject data;
	data.Set("here", JSONValue(std::move(here)));

	return JSONValue(std::move(data));
}

/// Fetches contents no larger than the chunker's smallest chunk in one request. Such a content is one chunk, whose hash
/// is the content's id, so its chunk list needn't be asked for.
ClientResult<HashMap<ContentHash, ByteBuffer>> ReadSmallContents(Connection& connection, Span<const FileRecord> files)
{
	HashMap<ContentHash, ByteBuffer> contents;
	HashSet<ContentHash> asked;
	GetChunksRequest request;

	for (const FileRecord& file : files)
	{
		if (file.Size > 0 && file.Size <= connection.GetChunkerSettings().MinSize && asked.Insert(file.ContentId))
		{
			request.Hashes.PushBack(file.ContentId);
		}
	}

	if (request.Hashes.IsEmpty())
	{
		return contents;
	}

	CR_TRY(connection.RequestStream<GetChunksResponse>(request, [&](GetChunksResponse&& frame) -> Result<> {
		for (WireChunk& chunk : frame.Chunks)
		{
			CR_TRY_ASSIGN(ByteBuffer decoded, DecodeChunk(chunk.Codec, chunk.Bytes.ToByteView(), chunk.Size, chunk.Hash));
			contents.Insert(chunk.Hash, std::move(decoded));
		}

		return {};
	}));

	return contents;
}

/// Reads revisions' contents: as "bytes" in base 64, or, past kMaxInlineBytes, written to a file "to" names, which is
/// said in "saved". A revision that removed the file, or that the server keeps no content of, has neither.
ClientResult<JSONArray> ReadContents(OperationContext& context, Connection& connection, Span<const FileRecord> files, StringView to)
{
	if (context.IsCancelled())
	{
		return MakeCancelledError();
	}

	CR_TRY_ASSIGN(const auto small, ReadSmallContents(connection, files));
	JSONArray contents;

	for (size_t index = 0; index < files.Size(); ++index)
	{
		const FileRecord& file = files[index];
		JSONObject content;
		content.Set("file", FileRecordToJson(file));

		if (IsRemovingAction(file.Action) || file.ContentId.IsZero())
		{
			content.Set("gone", JSONValue(true));
			contents.PushBack(JSONValue(std::move(content)));

			continue;
		}

		if (const auto found = small.Find(file.ContentId); found != small.end())
		{
			content.Set("bytes", JSONValue(ToBase64(found->Value.ToByteView())));
			contents.PushBack(JSONValue(std::move(content)));

			continue;
		}

		const bool save = file.Size > kMaxInlineBytes && !to.IsEmpty();
		const String target = files.Size() > 1 ? Format("{}-{}", to, index) : String(to);
		ByteBuffer bytes;
		File output;
		uint64 unchecked = 0;

		if (save)
		{
			CR_TRY(output.Open(target.View(), File::EModType::Write, File::EDataType::Binary));
		}

		CR_TRY(ReadContent(connection, nullptr, file.ContentId, file.Size, [&](ConstByteView part) -> Result<> {
			unchecked += part.Size();

			// Someone clicking through large files shouldn't wait for the ones they have left.
			if (unchecked >= kCancelCheckBytes)
			{
				unchecked = 0;

				if (context.IsCancelled())
				{
					return MakeCancelledError();
				}
			}

			if (save)
			{
				return output.WriteRaw(part.Data(), part.Size());
			}

			bytes.InsertRaw(part.Data(), part.Size());

			return {};
		}));

		if (save)
		{
			CR_TRY(output.Close());
			content.Set("saved", JSONValue(target));
		}
		else
		{
			content.Set("bytes", JSONValue(ToBase64(bytes.ToByteView())));
		}

		contents.PushBack(JSONValue(std::move(content)));
	}

	return contents;
}

/// The copy of a file on a shelf, as a revision to read the content of.
ClientResult<FileRecord> FindShelved(OperationContext& context, Connection& connection, PendingChangeId shelf, const String& path)
{
	CR_TRY_ASSIGN(const ShelfDescription described, DescribeShelf(connection, shelf, Span<const String>(&path, 1)));
	const String folded = FoldPathCase(path.View());

	if (FoldPathCase(described.Shelf.Stream.View()) == FoldPathCase(GetWorkspace(context).GetConfig().Stream.View()))
	{
		for (const ShelvedFileRecord& shelved : described.Files)
		{
			if (FoldPathCase(shelved.StreamPath.View()) == folded)
			{
				FileRecord file;
				file.StreamPath = shelved.StreamPath;
				file.Change = shelved.BaseChange;
				file.Action = shelved.Action;
				file.Type = shelved.Type;
				file.ContentId = shelved.ContentId;
				file.Size = shelved.Size;

				return file;
			}
		}
	}

	return RemoteError(EErrorCode::NotFound, Format("{} is not on shelf {}", path, shelf));
}

/// Revisions of files, each of "revisions" naming a "path" and a "change", the revision in effect there; without a
/// change it is the one the workspace has, or with "head" the stream's newest, or with "shelf" the copy on that shelf.
/// They come in that order, in as few trips to the server as Crumb allows.
ClientResult<JSONValue> ReadFileRevisions(OperationContext& context)
{
	struct ShelvedQuery
	{
		size_t Index = 0;
		PendingChangeId Shelf = kDefaultPendingChange;
		String Path;
	};

	Workspace& workspace = GetWorkspace(context);
	const JSONValue& revisions = context.Arg("revisions");
	const String to = context.Arg("to").ToString();
	const String stream_override = context.Arg("stream").ToString();
	ResolveRevisionsRequest request;
	request.Stream = stream_override.IsEmpty() ? workspace.GetConfig().Stream : stream_override;
	Array<size_t> places;
	Array<ShelvedQuery> shelved;

	if (!revisions.IsArray() || revisions.AsArray().IsEmpty())
	{
		return RemoteError(Error(String("Name the revisions to read")));
	}

	const size_t count = revisions.AsArray().Size();

	for (size_t index = 0; index < count; ++index)
	{
		const JSONValue& revision = revisions.AsArray()[index];
		CR_TRY_ASSIGN(String path, workspace.ResolveStreamPath(revision["path"].ToString().View(), StringView()));

		if (const String shelf = revision["shelf"].ToString(); !shelf.IsEmpty())
		{
			CR_TRY_ASSIGN(const PendingChangeId change, ParsePendingChangeId(shelf.View()));
			shelved.PushBack(ShelvedQuery{index, change, std::move(path)});

			continue;
		}

		places.PushBack(index);
		RevisionQuery& query = request.Queries.EmplaceBack();
		query.StreamPath = std::move(path);
		const uint64 change = revision["change"].ToUInt64(0);

		if (change > 0)
		{
			query.AtChange = ChangeId(change);
		}
		else if (!revision["head"].ToBool(false))
		{
			CR_TRY_ASSIGN(const Optional<HaveRow> have, workspace.GetHaveList().Find(query.StreamPath.View()));

			if (!have.HasValue())
			{
				return RemoteError(EErrorCode::NotFound, Format("The workspace doesn't have {}", query.StreamPath));
			}

			query.AtChange = have->Change;
		}
	}

	CR_TRY_ASSIGN(
		JSONArray contents,
		context.pSession->WithConnection<JSONArray>([&](Connection& connection) -> ClientResult<JSONArray> {
			Array<FileRecord> files(count);

			if (!places.IsEmpty())
			{
				CR_TRY_ASSIGN(const ResolveRevisionsResponse resolved, connection.Request<ResolveRevisionsResponse>(request));

				for (size_t index = 0; index < places.Size() && index < resolved.Files.Size(); ++index)
				{
					files[places[index]] = resolved.Files[index];
				}
			}

			for (const ShelvedQuery& query : shelved)
			{
				CR_TRY_ASSIGN(files[query.Index], FindShelved(context, connection, query.Shelf, query.Path));
			}

			return ReadContents(context, connection, Span<const FileRecord>(files.Data(), files.Size()), to.View());
		}));

	JSONObject data;
	data.Set("revisions", JSONValue(std::move(contents)));

	return JSONValue(std::move(data));
}

/// Opens the session's connection, so the first thing asked of it doesn't wait for that.
ClientResult<JSONValue> ConnectSession(OperationContext& context)
{
	CR_TRY(context.pSession->GetConnection());

	return JSONValue(JSONObject());
}

constexpr OperationEntry kHistoryOperations[] = {
	{"ws.connect", ESessionKind::Workspace, &ConnectSession, true},
	{"ws.log", ESessionKind::Workspace, &ListChanges, true},
	{"ws.describe", ESessionKind::Workspace, &DescribeSubmittedChange, true},
	{"ws.have", ESessionKind::Workspace, &CheckChanges, true},
	{"ws.read", ESessionKind::Workspace, &ReadFileRevisions, true},
};

} // namespace

Span<const OperationEntry> GetHistoryOperations()
{
	return Span<const OperationEntry>(kHistoryOperations, std::size(kHistoryOperations));
}

} // namespace CR::Loaf
