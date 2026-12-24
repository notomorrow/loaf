#include "LoafSession.hpp"

#include <Core/Format.hpp>
#include <Core/Threads/Scheduler.hpp>
#include <Core/Threads/Thread.hpp>
#include <Crumb/Client/Session.hpp>

// An older Crumb names its threads with an interned Name.
#if __has_include(<Core/Containers/Name.hpp>)
#	include <Core/Containers/Name.hpp>
#endif

namespace CR::Loaf {

namespace {

constexpr StringView kAppKey = "app";
constexpr StringView kServerPrefix = "server:";
constexpr StringView kWorkspacePrefix = "ws:";
constexpr StringView kWorkspaceLanePrefix = "ws+";

#if __has_include(<Core/Containers/Name.hpp>)
using ThreadName = Name;
#else
using ThreadName = StringView;
#endif

} // namespace

/// The thread under a session, which runs its scheduler's tasks oldest first until it is stopped.
class Session::WorkerThread final : public Thread<Scheduler>
{
public:
	explicit WorkerThread(StringView name) : Thread<Scheduler>(ThreadId(ThreadName(name), ThreadCategory::None)) {}

protected:
	void operator()() override
	{
		while (true)
		{
			ScheduledTask task;

			if (mScheduler.TryPop(task))
			{
				task.Execute();
				continue;
			}

			if (IsStopping())
			{
				break;
			}

			mScheduler.WaitForTasks(mbStopRequested);
		}
	}
};

Result<ESessionKind> ParseSessionKey(StringView key, StringView& out_target)
{
	if (key == kAppKey)
	{
		out_target = StringView();

		return ESessionKind::App;
	}

	if (key.StartsWith(kServerPrefix) && key.Size() > kServerPrefix.Size())
	{
		out_target = key.Substring(kServerPrefix.Size());

		return ESessionKind::Server;
	}

	if (key.StartsWith(kWorkspacePrefix) && key.Size() > kWorkspacePrefix.Size())
	{
		out_target = key.Substring(kWorkspacePrefix.Size());

		return ESessionKind::Workspace;
	}

	if (key.StartsWith(kWorkspaceLanePrefix))
	{
		const size_t colon = key.Find(':');

		if (colon != kInvalidIndex && colon > kWorkspaceLanePrefix.Size() && colon + 1 < key.Size())
		{
			out_target = key.Substring(colon + 1);

			return ESessionKind::Workspace;
		}
	}

	return CR_MAKE_ERROR("'{}' is not a session: use app, server:host:port, ws:<root> or ws+<lane>:<root>", key);
}

Session::Session(StringView key, ESessionKind kind, StringView target, uint32 index)
	: mKey(key), mKind(kind), mTarget(target), mpThread(MakeUnique<WorkerThread>(Format("LoafSession{}", index).View()))
{
	if (mKind == ESessionKind::Server)
	{
		mServer = target;
	}

	mpThread->Start();
}

Session::~Session()
{
	Stop();
}

void Session::Post(Function<void()> job)
{
	mpThread->GetScheduler().Enqueue(std::move(job), TaskEnqueueFlags::FireAndForget);
}

void Session::Stop()
{
	if (mpThread->CanJoin())
	{
		mpThread->Stop();
		mpThread->Join();
	}
}

ClientResult<> Session::Prepare()
{
	if (mKind != ESessionKind::Workspace || mWorkspace.HasValue())
	{
		return {};
	}

	Result<Workspace> opened = Workspace::Open(mTarget.View());

	if (!opened)
	{
		return RemoteError(std::move(opened.error()));
	}

	mServer = opened->GetConfig().Server;
	mWorkspace = std::move(*opened);

	return {};
}

ClientResult<Connection*> Session::GetConnection()
{
	if (mConnection.IsOpen())
	{
		return &mConnection;
	}

	if (mServer.IsEmpty())
	{
		return RemoteError(Error(String("This session talks to no server")));
	}

	ClientResult<> opened = OpenConnection();

	if (!opened && !opened.error().IsFromServer())
	{
		opened = OpenConnection();
	}

	if (!opened)
	{
		return std::unexpected(std::move(opened.error()));
	}

	return &mConnection;
}

void Session::Disconnect()
{
	mConnection.Close();
}

ClientResult<> Session::OpenConnection()
{
	CR_TRY_ASSIGN(const String token, FindServerToken(mServer.View()));
	const StringView workspace_name = mWorkspace.HasValue() ? mWorkspace->GetConfig().Name.View() : StringView();
	CR_TRY_ASSIGN(mConnection, Connection::Open(mServer.View(), token.View(), workspace_name));
	mUserName = mConnection.GetUserName();

	return {};
}

} // namespace CR::Loaf
