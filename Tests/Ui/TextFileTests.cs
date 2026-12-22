using System.Text;
using Loaf.Compare;

namespace Loaf.Ui.Tests;

/// <summary>Files come back byte for byte, whatever is in them.</summary>
public sealed class TextFileTests
{
	public static TheoryData<byte[]> Files => new()
	{
		"plain\n"u8.ToArray(),
		"caf\u00e9 \u65e5\r\n"u8.ToArray(),
		new byte[] { 0x63, 0xE9, 0x0A },
		new byte[] { 0xEF, 0xBB, 0xBF, 0x63, 0xE9, 0x0A },
		new byte[] { 0xEF, 0xBB, 0xBF, 0x63, 0xC3, 0xA9, 0x0A },
		new byte[] { 0xFF, 0xFE, 0x61, 0x00, 0x0A, 0x00 },
		new byte[] { 0xFF, 0xFE, 0x00, 0x00, 0x61, 0x00, 0x00, 0x00 },
		new byte[] { 0xFE, 0xFF, 0x00, 0x61 },
	};

	[Theory]
	[MemberData(nameof(Files))]
	public void SavingUnchangedTextChangesNoByte(byte[] bytes)
	{
		var file = TextFile.FromBytes("a.txt", bytes);
		Assert.False(file.IsBinary);
		Assert.Equal(bytes, file.Encode(file.Text));
	}

	/// <summary>Half a character of UTF-16 has no text, so the file is one to choose whole.</summary>
	[Fact]
	public void BrokenUtf16IsBinary() => Assert.True(TextFile.FromBytes("a.txt", [0xFF, 0xFE, 0x00, 0xD8, 0x61, 0x00]).IsBinary);

	[Fact]
	public void ANewCharacterLeavesTheOtherBytesAlone()
	{
		var file = TextFile.FromBytes("a.txt", [0x63, 0xE9, 0x0A]);
		Assert.Equal([0x63, 0xE9, 0x0A, .. "\u65e5"u8], file.Encode(file.Text + "\u65e5"));
	}

	[Fact]
	public void WritingAFileAnotherProgramHasOpenWorksAndLeavesNothingBehind()
	{
		var folder = Directory.CreateTempSubdirectory("loaf-tests-");

		try
		{
			var path = Path.Combine(folder.FullName, "a.txt");
			File.WriteAllText(path, "a long text that is there first\n");

			using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			{
				TextFile.Write(path, "short\n"u8.ToArray());
			}

			Assert.Equal("short\n", File.ReadAllText(path));
			TextFile.Write(path, "again\n"u8.ToArray());
			Assert.Equal("again\n", File.ReadAllText(path));
			Assert.Single(folder.GetFiles());
		}
		finally
		{
			folder.Delete(recursive: true);
		}
	}

	[Fact]
	public void AFailedWriteKeepsTheFileAndLeavesNothingBehind()
	{
		var folder = Directory.CreateTempSubdirectory("loaf-tests-");

		try
		{
			var path = Path.Combine(folder.FullName, "a.txt");
			File.WriteAllText(path, "kept\n");

			// Another program reading the file stops a write on Windows only. Elsewhere, a folder that can't be written does.
			if (OperatingSystem.IsWindows())
			{
				using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
				{
					Assert.ThrowsAny<IOException>(() => TextFile.Write(path, "lost\n"u8.ToArray()));
				}
			}
			else
			{
				File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
				Assert.Throws<UnauthorizedAccessException>(() => TextFile.Write(path, "lost\n"u8.ToArray()));
				File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
			}

			Assert.Equal("kept\n", File.ReadAllText(path));
			Assert.Single(folder.GetFiles());
		}
		finally
		{
			folder.Delete(recursive: true);
		}
	}
}
