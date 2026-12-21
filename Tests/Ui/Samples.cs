using Loaf.Compare;
using Loaf.Diff;

namespace Loaf.Ui.Tests;

/// <summary>A piece of code changed on two sides: clean changes, one made by both, a word merge and conflicts.</summary>
public static class Samples
{
	private static readonly string sFiller = string.Concat(Enumerable.Range(1, 24).Select(index =>
		$"\n/// Steps part {index} of the oven's self test.\nstatic bool TestPart{index}(Oven& oven)\n{{\n\treturn oven.Probe({index}) == EProbe::Ok;\n}}\n"));

	public static readonly string Base = """
		#include "Oven.hpp"
		#include "Dough.hpp"

		namespace Bakery {

		constexpr int kMaxLoaves = 12;
		constexpr float kProofSeconds = 5400.0f;

		void Oven::Preheat(float target)
		{
			mTarget = target;
			mState = EOvenState::Heating;
			Log("preheating to {}", target);
		}

		bool Oven::Load(const Dough& dough, int count)
		{
			if (count > kMaxLoaves)
			{
				return false;
			}

			for (int index = 0; index < count; ++index)
			{
				mSlots[index] = dough;
			}

			mLoaded = count;
			return true;
		}

		void Oven::Bake(float seconds)
		{
			mTimer.Start(seconds);
			mState = EOvenState::Baking;
		}

		""".ReplaceLineEndings("\n") + sFiller + "\n} // namespace Bakery\n";

	public static readonly string Yours = Base
		.Replace("#include \"Dough.hpp\"\n", "#include \"Dough.hpp\"\n#include \"Steam.hpp\"\n")
		.Replace("kMaxLoaves = 12", "kMaxLoaves = 16")
		.Replace("\tmLoaded = count;\n\treturn true;\n", "\tmLoaded = count;\n\tmSteam.Release();\n\treturn mSteam.IsReady();\n")
		.Replace("\tLog(\"preheating to {}\", target);\n", "\tLog(\"preheating to {} degrees\", target);\n\tmSteam.Prime();\n")
		.Replace("bool Oven::Load(const Dough& dough, int count)", "bool Oven::Load(const Dough& dough, size_t count)")
		.Replace("\t\tmSlots[index] = dough;\n", "\t\tmSlots[index] = dough;\n\t\tmSlots[index].Score();\n")
		.Replace("\tmTimer.Start(seconds);\n", "\tmTimer.Start(seconds * kAltitudeScale);\n")
		.Replace("return oven.Probe(9) == EProbe::Ok;", "return oven.Probe(9) != EProbe::Failed;");

	public static readonly string Theirs = Base
		.Replace("kProofSeconds = 5400.0f", "kProofSeconds = 7200.0f")
		.Replace("\tmLoaded = count;\n\treturn true;\n", "\tmLoaded = std::min(count, kMaxLoaves);\n\tNotifyListeners();\n\treturn mLoaded > 0;\n")
		.Replace("\tLog(\"preheating to {}\", target);\n", "\tLogInfo(\"oven: preheating to {}\", target);\n")
		.Replace("bool Oven::Load(const Dough& dough, int count)", "bool Oven::Load(const Dough& loaf, int count)")
		.Replace("\t\tmSlots[index] = dough;\n", "\t\tmSlots[index] = loaf;\n")
		.Replace("\tmTimer.Start(seconds);\n\tmState = EOvenState::Baking;\n", "\tmTimer.Start(seconds);\n\tmState = EOvenState::Baking;\n\tNotifyListeners();\n")
		.Replace("return oven.Probe(9) == EProbe::Ok;", "return oven.Probe(9) != EProbe::Failed;")
		.Replace("\n/// Steps part 14 of the oven's self test.\nstatic bool TestPart14(Oven& oven)\n{\n\treturn oven.Probe(14) == EProbe::Ok;\n}\n", "");

	public static MergeRequest Merge(Func<byte[], Task<string?>>? save = null) => new(
		"Source/Bakery/Oven.cpp",
		Stage.File("base", Base),
		Stage.File("yours", Yours),
		Stage.File("theirs", Theirs),
		new MergeLabels("Oven.cpp@118", "your open file", "@124 by ethan"),
		save ?? (_ => Task.FromResult<string?>(null)));

	public static DiffRequest Diff(bool editable = true) => new(
		"Source/Bakery/Oven.cpp",
		"Oven.cpp@118",
		Stage.File("left", Base),
		"C:/Work/Source/Bakery/Oven.cpp",
		Stage.File("right", Yours),
		editable);
}
