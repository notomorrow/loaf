#include "LoafJson.hpp"
#include "LoafOperations.hpp"

#include <Core/Format.hpp>
#include <Core/IO/FileSystem.hpp>
#include <Core/IO/Path.hpp>
#include <Crumb/Client/Administration.hpp>
#include <Crumb/Client/CreateWorkspace.hpp>
#include <Crumb/Client/ManageWorkspaces.hpp>
#include <Crumb/Client/ServerInfo.hpp>
#include <Crumb/Client/Streams.hpp>
#include <Crumb/Client/Workspace/Workspace.hpp>
#include <Crumb/Client/Workspace/WorkspaceConfig.hpp>
#include <Crumb/Common/Depot/DepotPath.hpp>

namespace CR::Loaf {

namespace {

/// The server's id, release, newest change and the depots with their streams.
ClientResult<JSONValue> GetInfo(OperationContext& context)
{
	CR_TRY_ASSIGN(
		const ServerInfo info,
		context.pSession->WithConnection<ServerInfo>([](Connection& connection) { return GetServerInfo(connection); }));

	JSONArray depots;

	for (const DepotStreams& depot : info.Depots)
	{
		JSONObject object;
		object.Set("name", JSONValue(depot.Name.View()));
		object.Set("streams", StringsToJson(Span<const String>(depot.Streams.Data(), depot.Streams.Size())));
		depots.PushBack(JSONValue(std::move(object)));
	}

	JSONObject data;
	data.Set("server", JSONValue(context.pSession->GetServer()));
	data.Set("serverId", JSONValue(info.ServerId.ToString()));
	data.Set("version", JSONValue(info.CrumbVersion.View()));
	data.Set("protocol", JSONValue(info.ProtocolVersion));
	data.Set("time", JSONValue(info.ServerTime));
	data.Set("latestChange", JSONValue(static_cast<uint64>(info.LatestChange)));
	data.Set("user", JSONValue(info.UserName.View()));
	data.Set("depots", JSONValue(std::move(depots)));

	return JSONValue(std::move(data));
}

/// The server's workspaces, each marked local when its root holds a workspace on this machine.
ClientResult<JSONValue> ListServerWorkspaces(OperationContext& context)
{
	const bool mine = context.Arg("mine").ToBool(true);
	CR_TRY_ASSIGN(
		const Array<WorkspaceRecord> records,
		context.pSession->WithConnection<Array<WorkspaceRecord>>([&](Connection& connection) {
			return ListWorkspaces(connection, mine ? connection.GetUserName() : StringView(), StringView());
		}));

	JSONArray workspaces;

	for (const WorkspaceRecord& record : records)
	{
		JSONValue value = WorkspaceRecordToJson(record);
		const String state_folder = JoinPath(record.Spec.Root.View(), Workspace::kStateFolderName);
		const String config_path = JoinPath(state_folder.View(), Workspace::kConfigFileName);
		bool is_local = false;

		if (FileExists(config_path.View()))
		{
			if (const Result<WorkspaceConfig> loaded = WorkspaceConfig::Load(config_path.View()); loaded)
			{
				is_local = FoldPathCase(loaded->Name.View()) == FoldPathCase(record.Spec.Name.View());
			}
		}

		value.AsObject().Set("local", JSONValue(is_local));
		workspaces.PushBack(std::move(value));
	}

	JSONObject data;
	data.Set("workspaces", JSONValue(std::move(workspaces)));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> CreateServerDepot(OperationContext& context)
{
	const String name = context.Arg("name").ToString();
	CR_TRY_ASSIGN(
		const CreateDepotResult created,
		context.pSession->WithConnection<CreateDepotResult>([&](Connection& connection) {
			return CreateDepot(connection, name.View());
		}));
	context.Lines.PushBack(Cli::OutputLine{
		String(created.bCreated ? "created" : "exists"),
		created.MainStreamRoot,
		String(created.bCreated ? "depot and its Main stream" : "the depot was already there")});

	JSONObject data;
	data.Set("created", JSONValue(created.bCreated));
	data.Set("mainStream", JSONValue(created.MainStreamRoot.View()));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> CreateServerUser(OperationContext& context)
{
	const String name = context.Arg("name").ToString();
	CR_TRY_ASSIGN(
		const CreateUserResult created,
		context.pSession->WithConnection<CreateUserResult>([&](Connection& connection) {
			return CreateUser(connection, name.View());
		}));
	context.Lines.PushBack(Cli::OutputLine{
		String(created.bCreated ? "created" : "exists"),
		name,
		String("a token comes from crumbd user token on the server")});

	JSONObject data;
	data.Set("created", JSONValue(created.bCreated));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> CreateServerWorkspace(OperationContext& context)
{
	CreateWorkspaceOptions options;
	options.Name = context.Arg("name").ToString();
	options.Stream = context.Arg("stream").ToString();
	options.Root = NormalizeSlashes(context.Arg("root").ToString().View());
	options.View = ReadStrings(context.Arg("view"));
	options.Host = context.Arg("host").ToString();
	const String line_endings = context.Arg("lineEndings").ToString();

	if (!line_endings.IsEmpty())
	{
		Result<ELineEndings> parsed = ParseLineEndings(line_endings.View());

		if (!parsed)
		{
			return RemoteError(std::move(parsed.error()));
		}

		options.LineEndings = *parsed;
	}

	CR_TRY_ASSIGN(
		const CreateWorkspaceResult created,
		context.pSession->WithConnection<CreateWorkspaceResult>([&](Connection& connection) {
			return CreateWorkspace(connection, options);
		}));
	context.AddLines(Cli::DescribeCreatedWorkspace(created));

	JSONObject data;
	data.Set("root", JSONValue(created.Root.View()));
	data.Set("workspace", WorkspaceRecordToJson(created.Record));
	data.Set("createdOnServer", JSONValue(created.bCreatedOnServer));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> DeleteServerWorkspace(OperationContext& context)
{
	const String name = context.Arg("name").ToString();
	const bool force = context.Arg("force").ToBool(false);
	CR_TRY_ASSIGN(
		const DeleteWorkspaceResult deleted,
		context.pSession->WithConnection<DeleteWorkspaceResult>([&](Connection& connection) {
			return DeleteWorkspace(connection, name.View(), force);
		}));
	context.Lines.PushBack(Cli::OutputLine{
		String(deleted.bDeleted ? "deleted" : "missing"),
		name,
		deleted.RevertedCount > 0 ? Format("reverted {} opened file(s)", deleted.RevertedCount) : String()});

	JSONObject data;
	data.Set("deleted", JSONValue(deleted.bDeleted));
	data.Set("reverted", JSONValue(deleted.RevertedCount));

	return JSONValue(std::move(data));
}

JSONValue StreamRecordToJson(const StreamRecord& stream)
{
	JSONObject object;
	object.Set("root", JSONValue(stream.Root.View()));
	object.Set("depot", JSONValue(stream.DepotName.View()));
	object.Set("name", JSONValue(stream.Name.View()));
	object.Set("parent", JSONValue(stream.ParentRoot.View()));
	object.Set("createdChange", JSONValue(static_cast<uint64>(stream.CreatedChange)));
	object.Set("closed", JSONValue(stream.bClosed));

	return JSONValue(std::move(object));
}

ClientResult<JSONValue> ListServerStreams(OperationContext& context)
{
	const String depot = context.Arg("depot").ToString();
	const bool include_closed = context.Arg("includeClosed").ToBool(false);
	CR_TRY_ASSIGN(
		const Array<StreamRecord> records,
		context.pSession->WithConnection<Array<StreamRecord>>([&](Connection& connection) {
			return ListStreams(connection, depot.View(), include_closed);
		}));

	JSONArray streams;
	streams.Reserve(records.Size());

	for (const StreamRecord& record : records)
	{
		streams.PushBack(StreamRecordToJson(record));
	}

	JSONObject data;
	data.Set("streams", JSONValue(std::move(streams)));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> CreateServerStream(OperationContext& context)
{
	CreateStreamOptions options;
	options.Root = context.Arg("root").ToString();
	options.ParentRoot = context.Arg("parent").ToString();
	const uint64 at_change = context.Arg("atChange").ToUInt64(0);
	if (at_change > 0)
	{
		options.AtChange = ChangeId(at_change);
	}
	options.Description = context.Arg("description").ToString();

	CR_TRY_ASSIGN(
		const CreateStreamClientResult created,
		context.pSession->WithConnection<CreateStreamClientResult>([&](Connection& connection) {
			return CreateStream(connection, options);
		}));
	context.Lines.PushBack(Cli::OutputLine{
		String("created"),
		created.Stream.Root,
		Format("branched {} file(s) from {} at @{}", created.FileCount, created.Stream.ParentRoot, static_cast<uint64>(created.Change))});

	JSONObject data;
	data.Set("stream", StreamRecordToJson(created.Stream));
	data.Set("change", JSONValue(static_cast<uint64>(created.Change)));
	data.Set("fileCount", JSONValue(created.FileCount));

	return JSONValue(std::move(data));
}

ClientResult<JSONValue> CloseServerStream(OperationContext& context)
{
	const String root = context.Arg("root").ToString();
	CR_TRY_ASSIGN(
		const StreamRecord closed,
		context.pSession->WithConnection<StreamRecord>([&](Connection& connection) {
			return CloseStream(connection, root.View());
		}));
	context.Lines.PushBack(Cli::OutputLine{String("closed"), closed.Root, String("stream closed")});

	JSONObject data;
	data.Set("stream", StreamRecordToJson(closed));

	return JSONValue(std::move(data));
}

constexpr OperationEntry kServerOperations[] = {
	{"server.info", ESessionKind::Server, &GetInfo, true},
	{"server.workspaces", ESessionKind::Server, &ListServerWorkspaces, true},
	{"server.streams", ESessionKind::Server, &ListServerStreams, true},
	{"server.createDepot", ESessionKind::Server, &CreateServerDepot},
	{"server.createUser", ESessionKind::Server, &CreateServerUser},
	{"server.createWorkspace", ESessionKind::Server, &CreateServerWorkspace},
	{"server.deleteWorkspace", ESessionKind::Server, &DeleteServerWorkspace},
	{"server.createStream", ESessionKind::Server, &CreateServerStream},
	{"server.closeStream", ESessionKind::Server, &CloseServerStream},
};

} // namespace

Span<const OperationEntry> GetServerOperations()
{
	return Span<const OperationEntry>(kServerOperations, std::size(kServerOperations));
}

} // namespace CR::Loaf
