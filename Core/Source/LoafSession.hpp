#pragma once

#include <Core/Containers/String.hpp>
#include <Core/Containers/StringView.hpp>
#include <Core/Function.hpp>
#include <Core/Memory/UniquePtr.hpp>
#include <Core/Result.hpp>
#include <Core/Utilities/Optional.hpp>
#include <Crumb/Client/ClientResult.hpp>
#include <Crumb/Client/Connection.hpp>
#include <Crumb/Client/Workspace/Workspace.hpp>

namespace CR::Loaf {

/// Who a session acts for, read from its key.
/// - App : the machine's own state, "app": credentials, workspace folders on disk
/// - Server : one server, "server:host:port", with a connection bound to no workspace
/// - Workspace : one workspace on this machine, "ws:<root>", owning it and a connection bound to it. "ws+<lane>:<root>"
///   is a further session over the same workspace, with a worker and a connection of its own, so what it is asked
///   doesn't wait for a scan or a sync in the others. A lane only reads
enum class ESessionKind : uint8
{
	App,
	Server,
	Workspace,
};

/// Reads a session key's kind and what follows its prefix. Fails for a key of no known kind or with nothing after it.
Result<ESessionKind> ParseSessionKey(StringView key, StringView& out_target);

/// One worker thread and the client state only it touches: the connection, opened on first use, and for a workspace
/// session the workspace, opened by its first request. Requests run one at a time in the order they were posted,
/// which is what a Connection and the have list need.
class Session
{
public:
	/// Makes a session for key and starts its worker.
	/// - index : a number no other session of the process has, for the worker thread's name
	Session(StringView key, ESessionKind kind, StringView target, uint32 index);
	~Session();

	Session(const Session&) = delete;
	Session& operator=(const Session&) = delete;

	CR_FORCEINLINE StringView GetKey() const
	{
		return mKey.View();
	}

	CR_FORCEINLINE ESessionKind GetKind() const
	{
		return mKind;
	}

	/// Queues job to run on the worker after every job posted before it.
	void Post(Function<void()> job);

	/// Lets the running job finish, drops the jobs still queued and joins the worker.
	void Stop();

	/// Opens the workspace on the first call, for a workspace session. Does nothing for the other kinds.
	ClientResult<> Prepare();

	/// The workspace. The session must be a prepared workspace session.
	CR_FORCEINLINE Workspace& GetWorkspace()
	{
		return *mWorkspace;
	}

	/// The server the session talks to, host:port, empty for the app session.
	CR_FORCEINLINE StringView GetServer() const
	{
		return mServer.View();
	}

	/// The user the connection logged in as, empty before it first opened.
	CR_FORCEINLINE StringView GetUserName() const
	{
		return mUserName.View();
	}

	CR_FORCEINLINE bool IsConnected() const
	{
		return mConnection.IsOpen();
	}

	/// Returns the open connection, opening it with the stored token when it isn't, and trying once more after a
	/// failure on this side.
	ClientResult<Connection*> GetConnection();

	/// Runs operation with the connection. When it fails on this side and the connection closed under it, the
	/// connection is reopened and the operation run once more, which every request allows.
	template <typename T>
	ClientResult<T> WithConnection(FunctionRef<ClientResult<T>(Connection&)> operation)
	{
		CR_TRY_ASSIGN(Connection* connection, GetConnection());
		ClientResult<T> result = operation(*connection);

		if (result || result.error().IsFromServer() || connection->IsOpen())
		{
			return result;
		}

		CR_TRY_ASSIGN(connection, GetConnection());

		return operation(*connection);
	}

	/// Closes the connection, so the next use opens a new one.
	void Disconnect();

private:
	class WorkerThread;

	ClientResult<> OpenConnection();

	String mKey;
	ESessionKind mKind = ESessionKind::App;
	String mTarget;
	String mServer;
	String mUserName;
	Optional<Workspace> mWorkspace;
	Connection mConnection;
	UniquePtr<WorkerThread> mpThread;
};

} // namespace CR::Loaf
