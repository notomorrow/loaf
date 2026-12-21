#pragma once

#include <Core/Containers/Array.hpp>
#include <Core/Containers/String.hpp>
#include <Core/Containers/StringView.hpp>
#include <Core/Json/JSON.hpp>
#include <Core/Memory/UniquePtr.hpp>
#include <Core/Threads/SpinLock.hpp>
#include <Core/Types.hpp>

#include <atomic>

namespace CR {

class TaskSystem;

} // namespace CR

namespace CR::Loaf {

class Session;

/// Wakes the front end when an event is queued. Called on worker threads.
using WakeFunction = void (*)(void* user);

/// The state behind the C API: the task system hashing and transfers run on, one Session per session key, the events
/// waiting for LoafPoll and the requests asked to stop.
class Runtime
{
public:
	Runtime(WakeFunction wake, void* wake_user);
	~Runtime();

	Runtime(const Runtime&) = delete;
	Runtime& operator=(const Runtime&) = delete;

	/// Reads a request and posts it to its session's worker. A request that can't be read, or names no operation, is
	/// answered at once with a failed event.
	void Send(StringView request_text);

	/// Marks a request as asked to stop.
	void Cancel(uint64 id);

	/// True when the request was asked to stop.
	bool IsCancelled(uint64 id) const;

	/// True once the front end is closing, when only what changes something is still run.
	CR_FORCEINLINE bool IsStopping() const
	{
		return mbStopping.load(std::memory_order_acquire);
	}

	/// Forgets that a finished request was asked to stop.
	void ForgetCancel(uint64 id);

	/// Queues an event and wakes the front end.
	void PushEvent(const JSONValue& event);

	/// Takes the oldest event's text, or returns false when none waits.
	bool PopEvent(String& out_text);

	CR_FORCEINLINE TaskSystem& GetTasks()
	{
		return *mpTasks;
	}

private:
	Session& FindOrAddSession(StringView key);

	WakeFunction mWake = nullptr;
	void* mpWakeUser = nullptr;
	UniquePtr<TaskSystem> mpTasks;
	std::atomic<bool> mbStopping = false;

	SpinLock mSessionsLock;
	Array<UniquePtr<Session>> mSessions;

	mutable SpinLock mEventsLock;
	Array<String> mEvents;
	size_t mEventHead = 0;

	mutable SpinLock mCancelLock;
	Array<uint64> mCancelled;
};

} // namespace CR::Loaf
