#include "LoafJson.hpp"

#include <Core/Reflection/Enum.hpp>
#include <Crumb/Cli/CliOutput.hpp>
#include <Crumb/Client/PendingChanges.hpp>

namespace CR::Loaf {

namespace {

uint64 ToNumber(ChangeId change)
{
	return static_cast<uint64>(change);
}

String Lowercase(StringView text)
{
	String lowered(text);

	for (size_t index = 0; index < lowered.Size(); ++index)
	{
		const char character = lowered[index];

		if (character >= 'A' && character <= 'Z')
		{
			lowered[index] = static_cast<char>(character - 'A' + 'a');
		}
	}

	return lowered;
}

/// The words a pending change goes by: "default" or "p31", and its number, 0 for the default one.
void SetPendingChange(JSONObject& object, PendingChangeId change)
{
	object.Set("change", JSONValue(FormatPendingChangeId(change)));
	object.Set("pending", JSONValue(static_cast<uint64>(change)));
}

} // namespace

String ActionWord(EFileAction action)
{
	return Lowercase(GetEnum<EFileAction>().NameOf(action));
}

Array<String> ReadStrings(const JSONValue& value)
{
	Array<String> strings;

	if (!value.IsArray())
	{
		return strings;
	}

	for (const JSONValue& element : value.AsArray())
	{
		if (element.IsString())
		{
			strings.PushBack(element.AsString());
		}
	}

	return strings;
}

JSONValue StringsToJson(Span<const String> strings)
{
	JSONArray array;
	array.Reserve(strings.Size());

	for (const String& text : strings)
	{
		array.PushBack(JSONValue(text.View()));
	}

	return JSONValue(std::move(array));
}

JSONValue FileTypeToJson(const FileType& type)
{
	JSONObject object;
	object.Set("name", JSONValue(type.ToString()));
	object.Set("binary", JSONValue(type.Base == EFileTypeBase::Binary));
	object.Set("exclusive", JSONValue(type.HasFlag(EFileTypeFlags::Exclusive)));
	object.Set("executable", JSONValue(type.HasFlag(EFileTypeFlags::Executable)));
	object.Set("writable", JSONValue(type.HasFlag(EFileTypeFlags::Writable)));
	object.Set("keepHead", JSONValue(type.KeepHead));

	return JSONValue(std::move(object));
}

JSONValue HaveRowToJson(const HaveRow& row)
{
	JSONObject object;
	object.Set("change", JSONValue(ToNumber(row.Change)));
	object.Set("type", FileTypeToJson(row.Type));
	object.Set("size", JSONValue(row.Size));

	return JSONValue(std::move(object));
}

JSONValue OpenedRowToJson(const OpenedRow& row)
{
	JSONObject object;
	object.Set("action", JSONValue(ActionWord(row.Action)));
	object.Set("base", JSONValue(ToNumber(row.BaseChange)));
	object.Set("type", FileTypeToJson(row.Type));
	SetPendingChange(object, row.PendingChange);
	object.Set("moveSource", JSONValue(row.MoveSource.View()));
	object.Set("moveTarget", JSONValue(row.MoveTarget.View()));
	object.Set("needsResolve", JSONValue(row.bNeedsResolve));
	object.Set("locked", JSONValue(row.bLocked));
	object.Set("head", JSONValue(ToNumber(row.HeadChange)));

	return JSONValue(std::move(object));
}

JSONValue FileStatusToJson(const WorkspaceFileStatus& status)
{
	JSONObject object;
	object.Set("path", JSONValue(status.StreamPath.View()));
	object.Set("state", JSONValue(Cli::GetFileStateWord(status.State)));
	object.Set("onDisk", JSONValue(status.bOnDisk));
	object.Set("differs", JSONValue(status.bDiffersFromBase));
	object.Set("needsResolve", JSONValue(status.bNeedsResolve));
	object.Set("badName", JSONValue(status.bBadName));
	object.Set("size", JSONValue(status.Size));
	object.Set("moveSource", JSONValue(status.MoveSource.View()));
	object.Set("moveTarget", JSONValue(status.MoveTarget.View()));

	if (status.Have.HasValue())
	{
		object.Set("have", HaveRowToJson(*status.Have));
	}

	if (status.Opened.HasValue())
	{
		object.Set("opened", OpenedRowToJson(*status.Opened));
	}

	return JSONValue(std::move(object));
}

JSONValue OpenedRecordToJson(const OpenedRecord& record)
{
	JSONObject object;
	object.Set("path", JSONValue(record.StreamPath.View()));
	object.Set("workspace", JSONValue(record.WorkspaceName.View()));
	object.Set("user", JSONValue(record.UserName.View()));
	SetPendingChange(object, record.Change);
	object.Set("action", JSONValue(ActionWord(record.Action)));
	object.Set("base", JSONValue(ToNumber(record.BaseChange)));
	object.Set("type", FileTypeToJson(record.Type));
	object.Set("moveSource", JSONValue(record.MoveSource.View()));
	object.Set("moveTarget", JSONValue(record.MoveTarget.View()));
	object.Set("locked", JSONValue(record.bLocked));
	object.Set("head", JSONValue(ToNumber(record.HeadChange)));
	object.Set("needsResolve", JSONValue(record.bNeedsResolve));
	object.Set("lockWorkspace", JSONValue(record.LockWorkspaceName.View()));
	object.Set("lockUser", JSONValue(record.LockUserName.View()));
	object.Set("lockTime", JSONValue(record.LockTime));
	object.Set("refusal", JSONValue(GetEnum<EErrorCode>().NameOf(record.Refusal)));
	object.Set("detail", JSONValue(record.IsRefused() ? Cli::DescribeRefusal(record) : Cli::DescribeOpenedDetail(record)));

	return JSONValue(std::move(object));
}

JSONValue OpenedRecordsToJson(Span<const OpenedRecord> records)
{
	JSONArray array;
	array.Reserve(records.Size());

	for (const OpenedRecord& record : records)
	{
		array.PushBack(OpenedRecordToJson(record));
	}

	return JSONValue(std::move(array));
}

JSONValue ChangeRecordToJson(const ChangeRecord& record)
{
	JSONObject object;
	object.Set("change", JSONValue(ToNumber(record.Change)));
	object.Set("user", JSONValue(record.UserName.View()));
	object.Set("workspace", JSONValue(record.WorkspaceName.View()));
	object.Set("stream", JSONValue(record.Stream.View()));
	object.Set("time", JSONValue(record.Time));
	object.Set("description", JSONValue(record.Description.View()));

	return JSONValue(std::move(object));
}

JSONValue FileRecordToJson(const FileRecord& record)
{
	JSONObject object;
	object.Set("path", JSONValue(record.StreamPath.View()));
	object.Set("change", JSONValue(ToNumber(record.Change)));
	object.Set("action", JSONValue(ActionWord(record.Action)));
	object.Set("type", FileTypeToJson(record.Type));
	object.Set("size", JSONValue(record.Size));
	object.Set("contentId", JSONValue(record.ContentId.ToString()));

	return JSONValue(std::move(object));
}

JSONValue PendingChangeToJson(const PendingChangeRecord& record)
{
	JSONObject object;
	SetPendingChange(object, record.Change);
	object.Set("workspace", JSONValue(record.WorkspaceName.View()));
	object.Set("user", JSONValue(record.UserName.View()));
	object.Set("created", JSONValue(record.CreateTime));
	object.Set("count", JSONValue(record.OpenedCount));
	object.Set("description", JSONValue(record.Description.View()));

	return JSONValue(std::move(object));
}

JSONValue ShelfToJson(const ShelfRecord& record)
{
	JSONObject object;
	SetPendingChange(object, record.Change);
	object.Set("user", JSONValue(record.OwnerName.View()));
	object.Set("workspace", JSONValue(record.WorkspaceName.View()));
	object.Set("stream", JSONValue(record.Stream.View()));
	object.Set("time", JSONValue(record.Time));
	object.Set("count", JSONValue(record.FileCount));
	object.Set("bytes", JSONValue(record.TotalBytes));
	object.Set("description", JSONValue(record.Description.View()));

	return JSONValue(std::move(object));
}

JSONValue ShelvedFileToJson(const ShelvedFileRecord& record)
{
	JSONObject object;
	object.Set("path", JSONValue(record.StreamPath.View()));
	object.Set("action", JSONValue(ActionWord(record.Action)));
	object.Set("base", JSONValue(ToNumber(record.BaseChange)));
	object.Set("type", FileTypeToJson(record.Type));
	object.Set("size", JSONValue(record.Size));
	object.Set("moveSource", JSONValue(record.MoveSource.View()));
	object.Set("moveTarget", JSONValue(record.MoveTarget.View()));

	return JSONValue(std::move(object));
}

JSONValue StackToJson(const StackRecord& record)
{
	JSONObject object;
	object.Set("name", JSONValue(record.Name.View()));
	object.Set("stream", JSONValue(record.Stream.View()));
	object.Set("created", JSONValue(record.CreateTime));
	object.Set("topVersion", JSONValue(record.TopVersion.View()));
	object.Set("topChange", JSONValue(ToNumber(record.TopChange)));

	return JSONValue(std::move(object));
}

JSONValue PancakeToJson(const PancakeRecord& record)
{
	JSONObject object;
	object.Set("stack", JSONValue(record.Stack.View()));
	object.Set("stream", JSONValue(record.Stream.View()));
	object.Set("number", JSONValue(record.Number));
	object.Set("version", JSONValue(record.Version.View()));
	object.Set("change", JSONValue(ToNumber(record.Change)));
	object.Set("user", JSONValue(record.UserName.View()));
	object.Set("time", JSONValue(record.Time));
	object.Set("withdrawn", JSONValue(record.bWithdrawn));
	object.Set("notes", JSONValue(record.Notes.View()));

	return JSONValue(std::move(object));
}

JSONValue InstalledPancakeToJson(const InstalledPancake& record)
{
	JSONObject object;
	object.Set("server", JSONValue(record.Server.View()));
	object.Set("stack", JSONValue(record.Stack.View()));
	object.Set("version", JSONValue(record.Version.View()));
	object.Set("number", JSONValue(record.Number));
	object.Set("change", JSONValue(ToNumber(record.Change)));
	object.Set("run", JSONValue(record.Run.View()));
	object.Set("filesCount", JSONValue(record.Files.Size()));

	return JSONValue(std::move(object));
}

JSONValue WorkspaceRecordToJson(const WorkspaceRecord& record)
{
	JSONObject object;
	object.Set("name", JSONValue(record.Spec.Name.View()));
	object.Set("owner", JSONValue(record.OwnerName.View()));
	object.Set("created", JSONValue(record.CreateTime));
	object.Set("host", JSONValue(record.Spec.Host.View()));
	object.Set("root", JSONValue(record.Spec.Root.View()));
	object.Set("stream", JSONValue(record.Spec.Stream.View()));
	object.Set("view", StringsToJson(Span<const String>(record.Spec.View.Data(), record.Spec.View.Size())));

	return JSONValue(std::move(object));
}

JSONValue SyncResultToJson(const SyncFilesResult& result, uint64 had)
{
	JSONArray files;
	files.Reserve(result.Files.Size());

	for (const SyncFileAction& file : result.Files)
	{
		JSONObject object;
		object.Set("path", JSONValue(file.StreamPath.View()));
		object.Set("action", JSONValue(Cli::GetSyncActionWord(file.Action)));
		object.Set("change", JSONValue(file.Target.HasValue() ? ToNumber(file.Target->Change) : uint64(0)));
		object.Set("size", JSONValue(file.Target.HasValue() ? file.Target->Size : uint64(0)));
		object.Set("reason", JSONValue(file.Reason.View()));
		object.Set("opened", JSONValue(Cli::GetOpenedSyncWord(file.Opened)));
		files.PushBack(JSONValue(std::move(object)));
	}

	JSONObject download;
	download.Set("files", JSONValue(result.Download.FilesPlaced));
	download.Set("fromCache", JSONValue(result.Download.ChunksFromCache));
	download.Set("fetched", JSONValue(result.Download.ChunksFetched));
	download.Set("raw", JSONValue(result.Download.RawBytes));
	download.Set("wire", JSONValue(result.Download.WireBytes));

	JSONObject object;
	object.Set("target", JSONValue(ToNumber(result.Target)));
	object.Set("preview", JSONValue(result.bPreview));
	object.Set("movedBase", JSONValue(result.bMovedBaseChange));
	object.Set("had", JSONValue(had));
	object.Set("files", JSONValue(std::move(files)));
	object.Set("download", JSONValue(std::move(download)));
	object.Set("scheduled", StringsToJson(Span<const String>(result.Scheduled.Data(), result.Scheduled.Size())));
	object.Set("scheduleError", JSONValue(result.ScheduleError.View()));

	return JSONValue(std::move(object));
}

JSONValue UploadToJson(const UploadStats& stats)
{
	JSONObject object;
	object.Set("chunks", JSONValue(stats.ChunksSent));
	object.Set("raw", JSONValue(stats.RawBytes));
	object.Set("wire", JSONValue(stats.WireBytes));

	return JSONValue(std::move(object));
}

JSONValue SubmitResultToJson(const SubmitChangeResult& result)
{
	JSONArray files;
	files.Reserve(result.Files.Size());

	for (const SubmittedFile& file : result.Files)
	{
		JSONObject object;
		object.Set("path", JSONValue(file.StreamPath.View()));
		object.Set("action", JSONValue(ActionWord(file.Action)));
		object.Set("type", FileTypeToJson(file.Type));
		object.Set("size", JSONValue(file.Size));
		files.PushBack(JSONValue(std::move(object)));
	}

	JSONObject object;
	object.Set("change", JSONValue(ToNumber(result.Change)));
	object.Set("files", JSONValue(std::move(files)));
	object.Set("unchanged", StringsToJson(Span<const String>(result.Unchanged.Data(), result.Unchanged.Size())));
	object.Set("missingChunks", JSONValue(result.MissingChunks));
	object.Set("upload", UploadToJson(result.Upload));
	object.Set("resumed", JSONValue(result.bResumed));

	return JSONValue(std::move(object));
}

JSONValue ReconcileResultToJson(const ReconcileResult& result)
{
	JSONArray planned;
	planned.Reserve(result.Planned.Size());

	for (const ReconcileEntry& entry : result.Planned)
	{
		JSONObject object;
		object.Set("path", JSONValue(entry.StreamPath.View()));
		object.Set("action", JSONValue(ActionWord(entry.Action)));
		object.Set("type", FileTypeToJson(entry.Type));
		object.Set("moveSource", JSONValue(entry.MoveSource.View()));
		object.Set("moveTarget", JSONValue(entry.MoveTarget.View()));
		planned.PushBack(JSONValue(std::move(object)));
	}

	JSONObject object;
	object.Set("planned", JSONValue(std::move(planned)));
	object.Set("opened", JSONValue(result.Opened.Size()));
	object.Set("refused", OpenedRecordsToJson(Span<const OpenedRecord>(result.Refused.Data(), result.Refused.Size())));
	object.Set("skipped", JSONValue(result.Skipped.Size()));
	object.Set("preview", JSONValue(result.bPreview));

	return JSONValue(std::move(object));
}

JSONValue ResolveResultToJson(const ResolveFilesResult& result)
{
	JSONArray files;
	files.Reserve(result.Files.Size());

	for (const ResolvedFile& file : result.Files)
	{
		JSONObject object;
		object.Set("path", JSONValue(file.StreamPath.View()));
		object.Set("localPath", JSONValue(file.LocalStreamPath.View()));
		object.Set("outcome", JSONValue(Cli::GetResolveOutcomeWord(file.Outcome)));
		object.Set("base", JSONValue(ToNumber(file.BaseChange)));
		object.Set("theirs", JSONValue(ToNumber(file.TheirsChange)));
		object.Set("conflicts", JSONValue(file.ConflictCount));
		object.Set("detail", JSONValue(file.Detail.View()));
		files.PushBack(JSONValue(std::move(object)));
	}

	JSONObject object;
	object.Set("files", JSONValue(std::move(files)));

	return JSONValue(std::move(object));
}

} // namespace CR::Loaf
