using System.Text;

namespace Loaf.Compare;

/// <summary>A file read for comparing: its text, and how to write text back the way the file had it.</summary>
public sealed class TextFile
{
	private static readonly UTF8Encoding sUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

	private TextFile(string path, byte[] bytes, string text, Encoding encoding, byte[] preamble, bool is_binary)
	{
		FilePath = path;
		Bytes = bytes;
		Text = text;
		Encoding = encoding;
		Preamble = preamble;
		IsBinary = is_binary;
	}

	public string FilePath { get; }

	public byte[] Bytes { get; }

	/// <summary>The file's text, empty for a binary one.</summary>
	public string Text { get; }

	public Encoding Encoding { get; }

	/// <summary>The byte order mark the file starts with, if any.</summary>
	public byte[] Preamble { get; }

	public bool IsBinary { get; }

	/// <summary>Whether text could be typed back to this file on disk.</summary>
	public bool IsWritable => File.Exists(FilePath) && !File.GetAttributes(FilePath).HasFlag(FileAttributes.ReadOnly);

	/// <summary>Reads a file. A null device, which version control tools pass for a side that isn't there, is empty.</summary>
	public static TextFile Read(string path) => FromBytes(path, IsNullDevice(path) ? [] : File.ReadAllBytes(path));

	public static bool IsNullDevice(string path) => path is "/dev/null" or "nul" or "NUL" or @"\\.\nul";

	public static TextFile FromBytes(string path, byte[] bytes)
	{
		// UTF-32's mark starts with UTF-16's, so it goes first.
		foreach (var marked in new Encoding[] { Encoding.UTF32, Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
		{
			var preamble = marked.GetPreamble();

			if (!bytes.AsSpan().StartsWith(preamble))
			{
				continue;
			}

			var file = new TextFile(path, bytes, marked.GetString(bytes, preamble.Length, bytes.Length - preamble.Length), marked, preamble, false);

			// Bytes the encoding has no characters for wouldn't come back as they were.
			return file.Encode(file.Text).AsSpan().SequenceEqual(bytes) ? file
				: marked == Encoding.UTF8 ? file.AsLatin1()
				: new TextFile(path, bytes, "", sUtf8, [], true);
		}

		if (bytes.AsSpan(0, Math.Min(bytes.Length, 8192)).Contains((byte)0))
		{
			return new TextFile(path, bytes, "", sUtf8, [], true);
		}

		try
		{
			return new TextFile(path, bytes, sUtf8.GetString(bytes), sUtf8, [], false);
		}
		catch (DecoderFallbackException)
		{
			// Not UTF-8: Latin-1 maps every byte to one character and back, so whatever it is survives the trip.
			return new TextFile(path, bytes, Encoding.Latin1.GetString(bytes), Encoding.Latin1, [], false);
		}
	}

	private bool IsLatin1 => Encoding.CodePage == Encoding.Latin1.CodePage;

	/// <summary>The same bytes with one character for each, after the byte order mark.</summary>
	private TextFile AsLatin1() =>
		new(FilePath, Bytes, Encoding.Latin1.GetString(Bytes, Preamble.Length, Bytes.Length - Preamble.Length), Encoding.Latin1, Preamble, false);

	/// <summary>
	/// Files to merge with each other, read so that text from one can be written to another. When one isn't UTF-8 all
	/// through, those that are get read byte for byte too, or its lines would come out encoded twice.
	/// </summary>
	public static TextFile[] Align(params TextFile[] files) => files.Any(file => file.IsLatin1)
		? [.. files.Select(file => !file.IsBinary && file.Encoding.CodePage == sUtf8.CodePage ? file.AsLatin1() : file)]
		: files;

	/// <summary>Text as bytes in this file's encoding. Characters that Latin-1 lacks go in as UTF-8, and the bytes around
	/// them stay as they are.</summary>
	public byte[] Encode(string text)
	{
		if (!IsLatin1 || text.All(c => c <= 0xFF))
		{
			return [.. Preamble, .. Encoding.GetBytes(text)];
		}

		var bytes = new List<byte>(Preamble);

		foreach (var rune in text.EnumerateRunes())
		{
			if (rune.Value <= 0xFF)
			{
				bytes.Add((byte)rune.Value);
			}
			else
			{
				bytes.AddRange(sUtf8.GetBytes(rune.ToString()));
			}
		}

		return [.. bytes];
	}

	/// <summary>Replaces a file in one step, so a crash leaves the old one or the new one. A file another program holds
	/// open can't be replaced, so it is written in place, with the new text kept beside it until that is done.</summary>
	public static void Write(string path, byte[] bytes)
	{
		var temp = $"{path}.{Guid.NewGuid():N}.loaf-tmp";

		try
		{
			File.WriteAllBytes(temp, bytes);
		}
		catch
		{
			File.Delete(temp);
			throw;
		}

		try
		{
			if (File.Exists(path))
			{
				File.Replace(temp, path, null);
			}
			else
			{
				File.Move(temp, path);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
		{
			WriteInPlace(path, bytes, temp);
		}
	}

	private static void WriteInPlace(string path, byte[] bytes, string temp)
	{
		FileStream stream;

		try
		{
			stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
		}
		catch
		{
			// Nothing was written, so there is nothing to recover.
			File.Delete(temp);
			throw;
		}

		try
		{
			using (stream)
			{
				stream.Write(bytes);
				stream.SetLength(bytes.Length);
			}
		}
		catch (IOException exception)
		{
			throw new IOException($"{exception.Message} The whole text is in {temp}.", exception);
		}

		File.Delete(temp);
	}
}
