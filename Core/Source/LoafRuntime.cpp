#include "LoafRuntime.hpp"

#include "LoafOperations.hpp"
#include "LoafSession.hpp"

#include <Core/Format.hpp>
#include <Core/Threads/LockGuard.hpp>
#include <Core/Threads/TaskSystem.hpp>

namespace CR::Loaf {

namespace {

/// The task pools hashing and transfers run on: more foreground workers than a command has, since a status of a large
/// workspace hashes many files and several sessions may work at once.
TaskSystemDesc MakeTaskSystemDesc()
{
	TaskSystemDesc desc;
	desc.NumForegroundWorkers = 4;
	desc.NumBackgroundWorkers = 1;
	desc.NumPriorityWorkers = 1;

	return desc;
}

} // namespace

Runtime::Runtime(WakeFunction wake, void* wake_user)
	: mWake(wake), mpWakeUser(wake_user), mpTasks(MakeUnique<TaskSystem>(MakeTaskSystemDesc()))
{
}

Runtime::~Runtime()
{
	mbStopping.store(true, std::memory_order_release);

	for (UniquePtr<Session>& session : mSessions)
	{
		session->Stop();
	}

	mSessions.Clear();
	mpTasks->Stop();
}

void Runtime::Send(StringView request_text)
{
	Result<JSONValue> parsed = ParseJSON(request_text);

	if (!parsed || !parsed->IsObject())
	{
		PushEvent(MakeFailedEvent(0, "", String("The request is not a JSON object"), EErrorCode::None, {}));

		return;
	}

	const uint64 id = (*parsed)["id"].ToUInt64();
	const String op = (*parsed)["op"].ToString();
	String key = (*parsed)["session"].ToString();

	if (key.IsEmpty())
	{
		key = "app";
	}

	const OperationEntry* entry = FindOperation(op.View());

	if (entry == nullptr)
	{
		PushEvent(MakeFailedEvent(id, op.View(), Format("loafcore has no operation '{}'", op), EErrorCode::None, {}));

		return;
	}

	StringView target;
	Result<ESessionKind> kind = ParseSessionKey(key.View(), target);

	if (!kind)
	{
		PushEvent(MakeFailedEvent(id, op.View(), String(kind.error().Message()), EErrorCode::None, {}));

		return;
	}

	if (*kind != entry->Kind)
	{
		PushEvent(MakeFailedEvent(id, op.View(), Format("'{}' can't run in session '{}'", op, key), EErrorCode::None, {}));

		return;
	}

	Session& session = FindOrAddSession(key.View());
	session.Post([this, &session, entry, id, request = std::move(*parsed)]() {
		RunOperation(*this, session, *entry, id, request["args"]);
	});
}

void Runtime::Cancel(uint64 id)
{
	UniqueLock lock(mCancelLock);
	mCancelled.PushBack(id);
}

bool Runtime::IsCancelled(uint64 id) const
{
	UniqueLock lock(mCancelLock);

	for (const uint64 cancelled : mCancelled)
	{
		if (cancelled == id)
		{
			return true;
		}
	}

	return false;
}

void Runtime::ForgetCancel(uint64 id)
{
	UniqueLock lock(mCancelLock);
	Array<uint64> kept;

	for (const uint64 cancelled : mCancelled)
	{
		if (cancelled != id)
		{
			kept.PushBack(cancelled);
		}
	}

	mCancelled = std::move(kept);
}

void Runtime::PushEvent(const JSONValue& event)
{
	String text = WriteJSON(event);

	{
		UniqueLock lock(mEventsLock);
		mEvents.PushBack(std::move(text));
	}

	if (mWake != nullptr)
	{
		mWake(mpWakeUser);
	}
}

bool Runtime::PopEvent(String& out_text)
{
	UniqueLock lock(mEventsLock);

	if (mEventHead >= mEvents.Size())
	{
		return false;
	}

	out_text = std::move(mEvents[mEventHead]);
	++mEventHead;

	if (mEventHead == mEvents.Size())
	{
		mEvents.Clear();
		mEventHead = 0;
	}

	return true;
}

Session& Runtime::FindOrAddSession(StringView key)
{
	UniqueLock lock(mSessionsLock);

	for (UniquePtr<Session>& session : mSessions)
	{
		if (session->GetKey() == key)
		{
			return *session;
		}
	}

	StringView target;
	const ESessionKind kind = *ParseSessionKey(key, target);
	const uint32 index = static_cast<uint32>(mSessions.Size());
	mSessions.PushBack(MakeUnique<Session>(key, kind, target, index));

	return *mSessions.Back();
}

} // namespace CR::Loaf
