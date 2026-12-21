namespace Loaf.Bridge;

// The shapes of loafcore's event data, as Source/LoafJson.cpp writes them. Every property has a default, so a field a
// newer or older loafcore leaves out reads as empty rather than failing.

public sealed record FileTypeDto(string Name = "Text", bool Binary = false, bool Exclusive = false);

public sealed record HaveDto(ulong Change = 0, FileTypeDto? Type = null, ulong Size = 0);

public sealed record OpenedDto(
	string Action = "",
	ulong Base = 0,
	FileTypeDto? Type = null,
	string Change = "default",
	ulong Pending = 0,
	string MoveSource = "",
	string MoveTarget = "",
	bool NeedsResolve = false,
	bool Locked = false,
	ulong Head = 0);

public sealed record FileStatusDto(
	string Path = "",
	string State = "",
	bool OnDisk = false,
	bool Differs = false,
	bool NeedsResolve = false,
	bool BadName = false,
	ulong Size = 0,
	HaveDto? Have = null,
	OpenedDto? Opened = null,
	string MoveSource = "",
	string MoveTarget = "");

public sealed record PendingChangeDto(
	string Change = "default",
	ulong Pending = 0,
	string Workspace = "",
	string User = "",
	ulong Created = 0,
	uint Count = 0,
	string Description = "");

public sealed record StatusDto(
	string Root = "",
	string Name = "",
	string Server = "",
	string Stream = "",
	ulong BaseChange = 0,
	bool Offline = false,
	string OfflineReason = "",
	bool All = false,
	string Mark = "",
	bool Same = false,
	List<FileStatusDto>? Files = null,
	List<PendingChangeDto>? Changes = null);

public sealed record ChangeDto(
	ulong Change = 0,
	string User = "",
	string Workspace = "",
	string Stream = "",
	ulong Time = 0,
	string Description = "",
	bool Here = true,
	bool Unsure = false,
	FileRecordDto? File = null);

/// <summary>Changes, newest first, and whether there are older ones.</summary>
public sealed record LogDto(List<ChangeDto>? Changes = null, bool More = false);

/// <summary>Of the changes asked about, those the workspace has all of.</summary>
public sealed record HereDto(List<ulong>? Here = null);

public sealed record FileRecordDto(
	string Path = "",
	ulong Change = 0,
	string Action = "",
	FileTypeDto? Type = null,
	ulong Size = 0,
	string ContentId = "");

public sealed record DescribeDto(ChangeDto? Change = null, List<FileRecordDto>? Files = null);

public sealed record DiffFileDto(
	string Path = "",
	string BaseLabel = "",
	string OtherLabel = "",
	bool Binary = false,
	bool Differs = false,
	ulong BaseSize = 0,
	ulong OtherSize = 0);

public sealed record DiffDto(List<DiffFileDto>? Files = null, string Text = "", bool Truncated = false);

/// <summary>One revision's content: its bytes, or the file a large one was saved to, or neither when it's gone.</summary>
public sealed record RevisionDto(FileRecordDto? File = null, byte[]? Bytes = null, string Saved = "", bool Gone = false);

public sealed record RevisionsDto(List<RevisionDto>? Revisions = null);

public sealed record OpenedRecordDto(
	string Path = "",
	string Workspace = "",
	string User = "",
	string Change = "default",
	ulong Pending = 0,
	string Action = "",
	ulong Base = 0,
	FileTypeDto? Type = null,
	string MoveSource = "",
	string MoveTarget = "",
	bool Locked = false,
	ulong Head = 0,
	bool NeedsResolve = false,
	string LockWorkspace = "",
	string LockUser = "",
	ulong LockTime = 0,
	string Refusal = "None",
	string Detail = "");

public sealed record OpenedListDto(List<OpenedRecordDto>? Files = null);

public sealed record OpeningDto(int Opened = 0, List<OpenedRecordDto>? Refused = null, int Skipped = 0);

public sealed record RevertDto(int Reverted = 0, int Skipped = 0);

public sealed record UnlockDto(int Unlocked = 0, int Broken = 0);

public sealed record SyncFileDto(string Path = "", string Action = "", ulong Change = 0, ulong Size = 0, string Reason = "", string Opened = "");

public sealed record DownloadDto(ulong Files = 0, ulong FromCache = 0, ulong Fetched = 0, ulong Raw = 0, ulong Wire = 0);

public sealed record SyncDto(
	ulong Target = 0,
	bool Preview = false,
	bool MovedBase = false,
	List<SyncFileDto>? Files = null,
	DownloadDto? Download = null,
	List<string>? Scheduled = null,
	string ScheduleError = "",
	ulong Had = 0);

public sealed record SubmittedFileDto(string Path = "", string Action = "", FileTypeDto? Type = null, ulong Size = 0);

public sealed record UploadDto(ulong Chunks = 0, ulong Raw = 0, ulong Wire = 0);

public sealed record SubmitDto(
	ulong Change = 0,
	List<SubmittedFileDto>? Files = null,
	List<string>? Unchanged = null,
	ulong MissingChunks = 0,
	UploadDto? Upload = null,
	bool Resumed = false);

public sealed record ReconcilePlanDto(string Path = "", string Action = "", FileTypeDto? Type = null, string MoveSource = "", string MoveTarget = "");

public sealed record ReconcileDto(List<ReconcilePlanDto>? Planned = null, int Opened = 0, List<OpenedRecordDto>? Refused = null, int Skipped = 0, bool Preview = false);

public sealed record ResolvedDto(
	string Path = "",
	string LocalPath = "",
	string Outcome = "",
	ulong Base = 0,
	ulong Theirs = 0,
	int Conflicts = 0,
	string Detail = "");

public sealed record ResolveDto(List<ResolvedDto>? Files = null);

public sealed record DepotDto(string Name = "", List<string>? Streams = null);

public sealed record ServerInfoDto(
	string Server = "",
	string ServerId = "",
	string Version = "",
	uint Protocol = 0,
	ulong Time = 0,
	ulong LatestChange = 0,
	string User = "",
	List<DepotDto>? Depots = null);

public sealed record WorkspaceRecordDto(
	string Name = "",
	string Owner = "",
	ulong Created = 0,
	string Host = "",
	string Root = "",
	string Stream = "",
	List<string>? View = null,
	bool Local = false);

public sealed record WorkspaceListDto(List<WorkspaceRecordDto>? Workspaces = null);

public sealed record CreatedWorkspaceDto(string Root = "", WorkspaceRecordDto? Workspace = null, bool CreatedOnServer = false);

public sealed record ProbeDto(string Root = "", string Name = "", string Server = "", string Stream = "");

public sealed record PathsDto(string Credentials = "", string Config = "");

public sealed record ServersDto(List<string>? Servers = null);

public sealed record LoginDto(string Server = "", string User = "");

public sealed record CreatedDepotDto(bool Created = false, string MainStream = "");

/// <summary>A file of the stream at head, and the change this workspace has it at, 0 for none.</summary>
public sealed record DepotFileDto(string Path = "", ulong Change = 0, string Action = "", FileTypeDto? Type = null, ulong Size = 0, ulong Have = 0);

public sealed record DepotListingDto(ulong Change = 0, string Stream = "", List<DepotFileDto>? Files = null, ulong Had = 0);
