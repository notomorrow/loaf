namespace Loaf.Bridge;

// The shapes of loafcore's event data, as Source/LoafJson.cpp writes them. Every property has a default, so a field a
// newer or older loafcore leaves out reads as empty rather than failing.

public sealed record FileTypeDto(
	string Name = "Text",
	bool Binary = false,
	bool Exclusive = false,
	bool Executable = false,
	bool Writable = false,
	uint KeepHead = 0);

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
	string ContentId = "",
	string MoveSource = "");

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

public sealed record OpenedListDto(List<OpenedRecordDto>? Files = null, List<PendingChangeDto>? Changes = null);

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

/// <summary>A pending change's files kept on the server. It is mine when this user owns it, and here when its change is
/// this workspace's.</summary>
public sealed record ShelfDto(
	string Change = "",
	ulong Pending = 0,
	string User = "",
	string Workspace = "",
	string Stream = "",
	ulong Time = 0,
	int Count = 0,
	ulong Bytes = 0,
	string Description = "",
	bool Mine = false,
	bool Here = false);

public sealed record ShelvesDto(List<ShelfDto>? Shelves = null);

public sealed record ShelvedFileDto(
	string Path = "",
	string Action = "",
	ulong Base = 0,
	FileTypeDto? Type = null,
	ulong Size = 0,
	string MoveSource = "",
	string MoveTarget = "");

public sealed record ShelfFilesDto(ShelfDto? Shelf = null, List<ShelvedFileDto>? Files = null);

public sealed record ShelveDto(string Shelf = "", bool Created = false, int Shelved = 0, int Reverted = 0, UploadDto? Upload = null);

/// <summary>A file unshelve left alone, and what forcing it would do: resolve, replace, discard, or nothing when it would
/// be refused again.</summary>
public sealed record UnshelveRefusalDto(string Path = "", string Detail = "", string Force = "");

/// <summary>What an unshelve did, or, when InTheWay has files, that it did nothing, since it would have replaced those on
/// disk, which nothing has opened.</summary>
public sealed record UnshelveDto(
	int Opened = 0,
	int NeedsResolve = 0,
	List<UnshelveRefusalDto>? Refused = null,
	List<string>? InTheWay = null);

public sealed record DeleteShelfDto(bool Deleted = false, int Removed = 0, int Remaining = 0);

public sealed record SubmitShelfDto(ulong Change = 0, int Count = 0);

public sealed record ReconcilePlanDto(string Path = "", string Action = "", FileTypeDto? Type = null, string MoveSource = "", string MoveTarget = "");

public sealed record ReconcileDto(List<ReconcilePlanDto>? Planned = null, int Opened = 0, List<OpenedRecordDto>? Refused = null, int Skipped = 0, bool Preview = false);

public sealed record ResolvedDto(
	string Path = "",
	string LocalPath = "",
	string Outcome = "",
	ulong Base = 0,
	ulong Theirs = 0,
	int Conflicts = 0,
	string Detail = "",
	string Shelf = "");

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

public sealed record MergeToolDto(string Pattern = "", string Command = "");

public sealed record WorkspaceInfoDto(
	string Root = "",
	string Name = "",
	string Server = "",
	string Stream = "",
	ulong BaseChange = 0,
	string LineEndings = "Native",
	List<string>? View = null,
	string IgnorePath = "",
	ulong CacheBytes = 0,
	List<MergeToolDto>? MergeTools = null);

public sealed record CacheClearDto(ulong ClearedBytes = 0, ulong RemovedFiles = 0);

public sealed record VerifyIssueDto(string Path = "", string Issue = "", string Detail = "");

public sealed record VerifyDto(ulong Checked = 0, List<VerifyIssueDto>? Issues = null);

public sealed record UndoFileDto(string Path = "", string Action = "", string Detail = "", bool Opened = false);

public sealed record UndoDto(ulong Change = 0, List<UndoFileDto>? Files = null);

public sealed record AnnotatedLineDto(uint Line = 0, ulong Change = 0, string User = "", ulong Time = 0, string Summary = "", string Text = "");

public sealed record AnnotateDto(string Path = "", ulong AtChange = 0, bool Binary = false, List<AnnotatedLineDto>? Lines = null);

public sealed record StreamDto(string Root = "", string Depot = "", string Name = "", string Parent = "", ulong CreatedChange = 0, bool Closed = false);

public sealed record StreamListDto(List<StreamDto>? Streams = null);

public sealed record CreatedStreamDto(StreamDto? Stream = null, ulong Change = 0, ulong FileCount = 0);

public sealed record StreamMergeEntryDto(
	string Path = "",
	string Action = "",
	ulong SourceChange = 0,
	ulong TargetChange = 0,
	string Detail = "",
	bool Conflict = false,
	bool Opened = false);

public sealed record StreamMergeDto(
	string SourceStream = "",
	ulong SourceChange = 0,
	bool Preview = false,
	List<StreamMergeEntryDto>? Entries = null);

/// <summary>A release stack belonging to a stream, with its top pancake when it has one.</summary>
public sealed record StackDto(
	string Name = "",
	string Stream = "",
	ulong Created = 0,
	string TopVersion = "",
	ulong TopChange = 0);

public sealed record StacksDto(List<StackDto>? Stacks = null);

public sealed record CreateStackDto(StackDto? Stack = null, bool Created = false);

/// <summary>One release tagged on a stack.</summary>
public sealed record PancakeDto(
	string Stack = "",
	string Stream = "",
	uint Number = 0,
	string Version = "",
	ulong Change = 0,
	string User = "",
	ulong Time = 0,
	bool Withdrawn = false,
	string Notes = "");

public sealed record PancakesDto(List<PancakeDto>? Pancakes = null);

public sealed record PublishPancakeDto(PancakeDto? Pancake = null, bool Published = false, bool HasRecipe = true);

public sealed record WithdrawPancakeDto(PancakeDto? Pancake = null);

/// <summary>What a folder on this device holds from a pancake install.</summary>
public sealed record InstalledPancakeDto(
	string Server = "",
	string Stack = "",
	string Version = "",
	uint Number = 0,
	ulong Change = 0,
	string Run = "",
	int FilesCount = 0);

public sealed record InspectPancakeDto(InstalledPancakeDto? Installed = null);

public sealed record InstallPancakeDto(
	InstalledPancakeDto? Installed = null,
	string Folder = "",
	ulong CarriedOver = 0,
	string LeftBehind = "",
	bool AlreadyBuilt = false,
	string LogPath = "");
