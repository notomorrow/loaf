#include "LoafJson.hpp"
#include "LoafOperations.hpp"
#include "LoafRuntime.hpp"

#include <Core/Format.hpp>
#include <Core/IO/FileSystem.hpp>
#include <Core/IO/Path.hpp>
#include <Crumb/Cli/PancakeOutput.hpp>
#include <Crumb/Client/Pancake/BuildPancake.hpp>
#include <Crumb/Client/Pancake/InstallPancake.hpp>
#include <Crumb/Client/Pancake/InstalledPancake.hpp>
#include <Crumb/Client/Pancake/PancakeRecipe.hpp>
#include <Crumb/Client/Pancake/Pancakes.hpp>
#include <Crumb/Common/Depot/DepotPath.hpp>
#include <Crumb/Common/Depot/PancakeSpec.hpp>

namespace CR::Loaf {

namespace {

StringView ProgressKindWord(EPancakeProgress kind)
{
	switch (kind)
	{
		case EPancakeProgress::Wait:
			return "wait";
		case EPancakeProgress::Fetch:
			return "fetch";
		case EPancakeProgress::Step:
			return "step";
		case EPancakeProgress::Output:
			return "output";
	}

	return "output";
}

String NormalizeFolder(StringView folder)
{
	return CollapseDotSegments(NormalizeSlashes(folder).View());
}

/// Stacks on the server, narrowed to the workspace's stream unless "all" is set.
ClientResult<JSONValue> ListStreamStacks(OperationContext& context)
{
	const bool all = context.Arg("all").ToBool(false);
	const String stream = FoldPathCase(GetWorkspace(context).GetConfig().Stream.View());
	CR_TRY_ASSIGN(
		const Array<StackRecord> stacks,
		context.pSession->WithConnection<Array<StackRecord>>([](Connection& connection) {
			return ListStacks(connection);
		}));

	JSONArray list;
	list.Reserve(stacks.Size());

	for (const StackRecord& stack : stacks)
	{
		if (all || FoldPathCase(stack.Stream.View()) == stream)
		{
			list.PushBack(StackToJson(stack));
		}
	}

	JSONObject data;
	data.Set("stacks", JSONValue(std::move(list)));

	return JSONValue(std::move(data));
}

/// Creates a release stack for this workspace's stream.
ClientResult<JSONValue> CreateStreamStack(OperationContext& context)
{
	const String name = context.Arg("name").ToString();

	if (Result<> valid = ValidateStackName(name.View()); !valid)
	{
		return RemoteError(std::move(valid.error()));
	}

	const String stream = GetWorkspace(context).GetConfig().Stream;
	CR_TRY_ASSIGN(
		const CreateStackResult created,
		context.pSession->WithConnection<CreateStackResult>([&](Connection& connection) {
			return CreateStack(connection, name.View(), stream.View());
		}));
	context.Lines.PushBack(Cli::DescribeStack(created.Stack, created.bCreated ? "created" : "exists"));

	JSONObject data;
	data.Set("stack", StackToJson(created.Stack));
	data.Set("created", JSONValue(created.bCreated));

	return JSONValue(std::move(data));
}

/// A stack's releases, newest first.
ClientResult<JSONValue> ListStackPancakes(OperationContext& context)
{
	const String stack = context.Arg("stack").ToString();

	if (Result<> valid = ValidateStackName(stack.View()); !valid)
	{
		return RemoteError(std::move(valid.error()));
	}

	ListPancakesOptions options;
	options.Stack = stack;
	options.MaxPancakes = static_cast<uint32>(context.Arg("max").ToUInt64(0));
	options.bIncludeWithdrawn = context.Arg("includeWithdrawn").ToBool(false);
	CR_TRY_ASSIGN(
		const Array<PancakeRecord> pancakes,
		context.pSession->WithConnection<Array<PancakeRecord>>([&](Connection& connection) {
			return ListPancakes(connection, options);
		}));

	JSONArray list;
	list.Reserve(pancakes.Size());

	for (const PancakeRecord& pancake : pancakes)
	{
		list.PushBack(PancakeToJson(pancake));
	}

	JSONObject data;
	data.Set("pancakes", JSONValue(std::move(list)));

	return JSONValue(std::move(data));
}

/// Tags a submitted change as a release version on a stack.
ClientResult<JSONValue> PublishStackPancake(OperationContext& context)
{
	const String stack = context.Arg("stack").ToString();
	const String version = context.Arg("version").ToString();

	if (Result<> valid = ValidateStackName(stack.View()); !valid)
	{
		return RemoteError(std::move(valid.error()));
	}

	if (Result<> valid = ValidatePancakeVersion(version.View()); !valid)
	{
		return RemoteError(std::move(valid.error()));
	}

	PublishPancakeOptions options;
	options.Stack = stack;
	options.Version = version;
	options.Notes = context.Arg("notes").ToString();
	const uint64 change = context.Arg("change").ToUInt64(0);

	if (change > 0)
	{
		options.Change = ChangeId(change);
	}

	CR_TRY_ASSIGN(
		const PublishPancakeResult published,
		context.pSession->WithConnection<PublishPancakeResult>([&](Connection& connection) {
			return PublishPancake(connection, options);
		}));
	const PancakeRecord& pancake = published.Pancake;
	const StringView state = published.bPublished ? "published" : pancake.bWithdrawn ? "withdrawn" : "exists";
	context.Lines.PushBack(Cli::DescribePancake(pancake, state));

	bool has_recipe = true;

	if (ClientResult<bool> recipe = context.pSession->WithConnection<bool>([&](Connection& connection) {
			return HasPancakeRecipe(connection, pancake.Stream.View(), pancake.Change);
		});
		recipe)
	{
		has_recipe = *recipe;
	}

	if (!has_recipe)
	{
		context.Lines.PushBack(Cli::OutputLine{
			String("warning"),
			Format("{}@{}", pancake.Stack, pancake.Version),
			Format("can't be built, as {}@{} has no {}", pancake.Stream, pancake.Change, PancakeRecipe::kFileName)});
	}

	JSONObject data;
	data.Set("pancake", PancakeToJson(pancake));
	data.Set("published", JSONValue(published.bPublished));
	data.Set("hasRecipe", JSONValue(has_recipe));

	return JSONValue(std::move(data));
}

/// Withdraws a release version from a stack, or offers it again when "withdrawn" is false.
ClientResult<JSONValue> WithdrawStackPancake(OperationContext& context)
{
	const String stack = context.Arg("stack").ToString();
	const String version = context.Arg("version").ToString();
	const bool withdrawn = context.Arg("withdrawn").ToBool(true);

	if (Result<> valid = ValidateStackName(stack.View()); !valid)
	{
		return RemoteError(std::move(valid.error()));
	}

	if (Result<> valid = ValidatePancakeVersion(version.View()); !valid)
	{
		return RemoteError(std::move(valid.error()));
	}

	CR_TRY_ASSIGN(
		const PancakeRecord pancake,
		context.pSession->WithConnection<PancakeRecord>([&](Connection& connection) {
			return WithdrawPancake(connection, stack.View(), version.View(), withdrawn);
		}));
	context.Lines.PushBack(Cli::DescribePancake(pancake, pancake.bWithdrawn ? "withdrawn" : "pancake"));

	JSONObject data;
	data.Set("pancake", PancakeToJson(pancake));

	return JSONValue(std::move(data));
}

/// Builds a stack's pancake (or reuses a cached build) and installs it into "folder" on this machine.
ClientResult<JSONValue> InstallStackPancake(OperationContext& context)
{
	const String stack = context.Arg("stack").ToString();
	const String version = context.Arg("version").ToString();
	const String raw_folder = context.Arg("folder").ToString();

	if (Result<> valid = ValidateStackName(stack.View()); !valid)
	{
		return RemoteError(std::move(valid.error()));
	}

	if (!version.IsEmpty())
	{
		if (Result<> valid = ValidatePancakeVersion(version.View()); !valid)
		{
			return RemoteError(std::move(valid.error()));
		}
	}

	if (raw_folder.IsEmpty())
	{
		return RemoteError(Error(String("Choose a folder on this machine to install into")));
	}

	const String folder = NormalizeFolder(raw_folder.View());

	if (Result<> ok = CheckInstallFolder(folder.View(), stack.View()); !ok)
	{
		return RemoteError(std::move(ok.error()));
	}

	CR_TRY_ASSIGN(
		const PancakeRecord pancake,
		context.pSession->WithConnection<PancakeRecord>([&](Connection& connection) {
			return GetPancake(connection, stack.View(), version.View());
		}));

	if (Result<> ok = CheckInstallFolder(folder.View(), pancake.Stack.View()); !ok)
	{
		return RemoteError(std::move(ok.error()));
	}

	BuildPancakeOptions build;
	const String raw_work = context.Arg("workFolder").ToString();

	if (!raw_work.IsEmpty())
	{
		build.WorkFolder = NormalizeFolder(raw_work.View());
	}

	build.WaitSeconds = static_cast<uint32>(context.Arg("waitSeconds").ToUInt64(10));
	build.bRebuild = context.Arg("rebuild").ToBool(false);
	build.Transfer = MakeTransfer(context);
	build.OnProgress = [&context](EPancakeProgress kind, StringView text) -> Result<> {
		if (context.IsCancelled())
		{
			return Error(String(MakeCancelledError().Message()));
		}

		JSONObject progress;
		progress.Set("kind", JSONValue(ProgressKindWord(kind)));
		progress.Set("text", JSONValue(text));
		context.Progress(std::move(progress));

		return {};
	};

	CR_TRY_ASSIGN(
		const BuiltPancake built,
		context.pSession->WithConnection<BuiltPancake>([&](Connection& connection) {
			return BuildPancake(connection, pancake, build);
		}));
	context.Lines.PushBack(Cli::DescribeBuiltPancake(built));

	if (context.IsCancelled())
	{
		return MakeCancelledError();
	}

	JSONObject swapping;
	swapping.Set("kind", JSONValue("install"));
	swapping.Set("text", JSONValue(Format("Installing into {}", folder).View()));
	context.Progress(std::move(swapping));

	Result<InstallPancakeResult> installed = InstallPancake(built.Folder.View(), folder.View(), build.WaitSeconds);

	if (!installed)
	{
		return RemoteError(std::move(installed.error()));
	}

	context.AddLines(Cli::DescribeInstalledPancake(*installed, folder.View()));

	JSONObject data;
	data.Set("installed", InstalledPancakeToJson(installed->Pancake));
	data.Set("folder", JSONValue(folder.View()));
	data.Set("carriedOver", JSONValue(installed->NumCarriedOver));
	data.Set("leftBehind", JSONValue(installed->LeftBehind.View()));
	data.Set("alreadyBuilt", JSONValue(built.bAlreadyBuilt));
	data.Set("logPath", JSONValue(built.LogPath.View()));

	return JSONValue(std::move(data));
}

/// Reads the .pancake metadata in a folder on this machine, or null when the folder holds none.
ClientResult<JSONValue> InspectInstalledPancake(OperationContext& context)
{
	const String raw_folder = context.Arg("folder").ToString();
	JSONObject data;

	if (raw_folder.IsEmpty())
	{
		data.Set("installed", JSONValue());

		return JSONValue(std::move(data));
	}

	const String folder = NormalizeFolder(raw_folder.View());

	if (!FolderExists(folder.View()))
	{
		data.Set("installed", JSONValue());

		return JSONValue(std::move(data));
	}

	Result<Optional<InstalledPancake>> loaded = InstalledPancake::Load(folder.View());

	if (!loaded)
	{
		return RemoteError(std::move(loaded.error()));
	}

	if (loaded->HasValue())
	{
		data.Set("installed", InstalledPancakeToJson(**loaded));
	}
	else
	{
		data.Set("installed", JSONValue());
	}

	return JSONValue(std::move(data));
}

constexpr OperationEntry kPancakeOperations[] = {
	{"ws.stacks", ESessionKind::Workspace, &ListStreamStacks, true},
	{"ws.stack.create", ESessionKind::Workspace, &CreateStreamStack},
	{"ws.pancakes", ESessionKind::Workspace, &ListStackPancakes, true},
	{"ws.pancake.publish", ESessionKind::Workspace, &PublishStackPancake},
	{"ws.pancake.withdraw", ESessionKind::Workspace, &WithdrawStackPancake},
	{"ws.pancake.install", ESessionKind::Workspace, &InstallStackPancake},
	{"app.pancake.inspect", ESessionKind::App, &InspectInstalledPancake, true},
};

} // namespace

Span<const OperationEntry> GetPancakeOperations()
{
	return Span<const OperationEntry>(kPancakeOperations, std::size(kPancakeOperations));
}

} // namespace CR::Loaf
