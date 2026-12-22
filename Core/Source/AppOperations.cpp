#include "LoafJson.hpp"
#include "LoafOperations.hpp"

#include <Core/Format.hpp>
#include <Core/IO/FileSystem.hpp>
#include <Core/IO/Path.hpp>
#include <Crumb/Client/Credentials.hpp>
#include <Crumb/Client/Session.hpp>
#include <Crumb/Client/Workspace/Workspace.hpp>
#include <Crumb/Client/Workspace/WorkspaceConfig.hpp>

namespace CR::Loaf {

namespace {

template <typename T>
ClientResult<T> FromLocal(Result<T>&& result)
{
	if (!result)
	{
		return RemoteError(std::move(result.error()));
	}

	if constexpr (std::is_void_v<T>)
	{
		return {};
	}
	else
	{
		return std::move(*result);
	}
}

/// The servers crumb login stored tokens for, never the tokens.
ClientResult<JSONValue> ListServers(OperationContext&)
{
	CR_TRY_ASSIGN(const Credentials credentials, FromLocal(Credentials::LoadDefault()));
	JSONArray servers;

	for (const ServerCredential& entry : credentials.GetEntries())
	{
		servers.PushBack(JSONValue(entry.Server.View()));
	}

	JSONObject data;
	data.Set("servers", JSONValue(std::move(servers)));

	return JSONValue(std::move(data));
}

/// Logs in to a server with a token or username/password and stores the token, as crumb login does.
ClientResult<JSONValue> LoginServer(OperationContext& context)
{
	const String server = context.Arg("server").ToString();
	const String token = context.Arg("token").ToString();
	const String user = context.Arg("user").ToString();
	const String password = context.Arg("password").ToString();
	String user_name;

	if (!user.IsEmpty() && token.IsEmpty())
	{
		CR_TRY_ASSIGN(Connection connection, Connection::Connect(server.View()));
		CR_TRY_ASSIGN(const LoginResponse response, connection.LoginWithPassword(user.View(), password.View()));
		CR_TRY_ASSIGN(const String creds_path, FromLocal(Credentials::GetDefaultPath()));
		CR_TRY_ASSIGN(Credentials credentials, FromLocal(Credentials::Load(creds_path.View())));
		credentials.SetToken(server.View(), response.Token.View());
		CR_TRY(FromLocal(credentials.Save(creds_path.View())));
		user_name = response.UserName;
	}
	else
	{
		CR_TRY(Login(server.View(), token.View(), StringView(), user_name));
	}

	context.Lines.PushBack(Cli::OutputLine{String("login"), server, Format("as {}", user_name)});

	JSONObject data;
	data.Set("server", JSONValue(server.View()));
	data.Set("user", JSONValue(user_name.View()));

	return JSONValue(std::move(data));
}

/// Drops a server's stored token, as crumb logout does.
ClientResult<JSONValue> LogoutServer(OperationContext& context)
{
	const String server = context.Arg("server").ToString();
	CR_TRY_ASSIGN(const bool dropped, Logout(server.View(), StringView()));
	context.Lines.PushBack(Cli::OutputLine{String("logout"), server, String(dropped ? "" : "no token was stored")});

	JSONObject data;
	data.Set("dropped", JSONValue(dropped));

	return JSONValue(std::move(data));
}

/// Where Crumb keeps its credentials, the folder Loaf keeps its own settings in too.
ClientResult<JSONValue> GetPaths(OperationContext&)
{
	CR_TRY_ASSIGN(const String credentials, FromLocal(Credentials::GetDefaultPath()));

	JSONObject data;
	data.Set("credentials", JSONValue(credentials.View()));
	data.Set("config", JSONValue(FolderOf(credentials.View())));

	return JSONValue(std::move(data));
}

/// Finds the workspace that holds a folder and reads its config, without opening its state.
ClientResult<JSONValue> ProbeWorkspace(OperationContext& context)
{
	const String folder = NormalizeSlashes(context.Arg("folder").ToString().View());
	CR_TRY_ASSIGN(const String root, FromLocal(Workspace::FindRoot(folder.View())));
	const String config_path = JoinPath(JoinPath(root.View(), Workspace::kStateFolderName).View(), Workspace::kConfigFileName);
	CR_TRY_ASSIGN(const WorkspaceConfig config, FromLocal(WorkspaceConfig::Load(config_path.View())));

	JSONObject data;
	data.Set("root", JSONValue(root.View()));
	data.Set("name", JSONValue(config.Name.View()));
	data.Set("server", JSONValue(config.Server.View()));
	data.Set("stream", JSONValue(config.Stream.View()));

	return JSONValue(std::move(data));
}

constexpr OperationEntry kAppOperations[] = {
	{"app.servers", ESessionKind::App, &ListServers, true},
	{"app.login", ESessionKind::App, &LoginServer},
	{"app.logout", ESessionKind::App, &LogoutServer},
	{"app.paths", ESessionKind::App, &GetPaths, true},
	{"app.probe", ESessionKind::App, &ProbeWorkspace, true},
};

} // namespace

Span<const OperationEntry> GetAppOperations()
{
	return Span<const OperationEntry>(kAppOperations, std::size(kAppOperations));
}

} // namespace CR::Loaf
