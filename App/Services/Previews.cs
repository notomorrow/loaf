using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Loaf.Services;

/// <summary>A name and a value in a preview's details.</summary>
public sealed record PreviewFact(string Name, string Value);

/// <summary>A picture found inside another file, such as a texture packed into a glTF model.</summary>
public sealed record PreviewImage(string Name, Bitmap Bitmap, string Facts)
{
	/// <summary>Small textures blown up to a thumbnail keep their pixels sharp.</summary>
	public bool IsSmall => Bitmap.PixelSize.Width < 128;
}

/// <summary>What one file became for the preview pane.</summary>
public sealed class PreviewContent
{
	/// <summary>text, image, model, audio or message.</summary>
	public string Mode { get; init; } = "message";

	/// <summary>One line about the file, under its name.</summary>
	public string Facts { get; init; } = "";

	public string Text { get; init; } = "";

	/// <summary>The TextMate scope to colour the text with, or empty for none.</summary>
	public string Scope { get; init; } = "";

	public bool IsTruncated { get; init; }
	public Bitmap? Image { get; init; }
	public IReadOnlyList<PreviewFact> Details { get; init; } = [];
	public IReadOnlyList<PreviewImage> Images { get; init; } = [];

	/// <summary>An audio file's waveform: a minimum and a maximum from -1 to 1 for each column.</summary>
	public float[]? Peaks { get; init; }

	public string Message { get; init; } = "";
	public string MessageIcon { get; init; } = "\uE8A5";
}

/// <summary>
/// Turns a file's bytes into something to look at: highlighted text, a picture, what a glTF model holds, an audio
/// waveform, or a hex dump when nothing else fits. Runs off the UI thread.
/// </summary>
public static class Previews
{
	/// <summary>The most bytes read for any preview. Pictures, models and audio past it are described, not shown.</summary>
	public const int kMaxRead = 96 << 20;

	private const int kMaxText = 8 << 20;
	private const int kMaxHex = 64 << 10;
	private const int kPeakColumns = 1400;
	private const int kMaxPackedImages = 24;

	private static readonly HashSet<string> sPictures = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ico", ".wbmp"];

	public static PreviewContent Decode(string name, byte[] data, long total)
	{
		var extension = Path.GetExtension(name).ToLowerInvariant();
		var whole = data.LongLength == total;

		try
		{
			if (sPictures.Contains(extension))
			{
				return whole ? Picture(extension, data, total) : TooLarge("picture", total);
			}
		}
		catch (Exception exception) when (exception is not OutOfMemoryException)
		{
			// Named like a picture but not one: show its bytes, and say so.
			return Hex(data, total, $"{Label(extension)} that isn't a readable picture");
		}

		try
		{

			switch (extension)
			{
				case ".tga": return whole ? Targa(data, total) : TooLarge("picture", total);
				case ".dds": return DirectDrawSurface(data, total);
				case ".psd": return Photoshop(data, total);
				case ".glb" or ".gltf": return whole ? Gltf(extension, data, total) : TooLarge("model", total);
				case ".wav": return whole ? Wave(data, total) : TooLarge("sound", total);
				case ".ogg" or ".opus": return Ogg(data, total);
				case ".flac": return Flac(data, total);
				case ".mp3" or ".aac" or ".m4a" or ".wma":
					return Message($"{Label(extension)} audio · {Fmt.Bytes((ulong)total)}",
						"Loaf draws waveforms for WAV files. Open this one in a player to hear it.", "\uE8D6");
			}
		}
		catch (Exception exception) when (exception is not OutOfMemoryException)
		{
			return Message($"{Label(extension)} · {Fmt.Bytes((ulong)total)}", $"Loaf couldn't read this file: {exception.Message}", "\uE783");
		}

		return LooksLikeText(data) ? Text(name, data, total) : Hex(data, total);
	}

	/// <summary>The TextMate scope for a file's name, Loaf's own choices first.</summary>
	public static string ScopeFor(string name)
	{
		var file = Path.GetFileName(name).ToLowerInvariant();
		var extension = Path.GetExtension(name).ToLowerInvariant();

		if (file is ".gitignore" or ".crumbignore" or ".p4ignore" or ".dockerignore")
		{
			return Grammars.ScopeForLanguage("ignore");
		}

		return extension switch
		{
			".cpp" or ".cc" or ".cxx" or ".c++" or ".hpp" or ".hh" or ".hxx" or ".h" or ".inl" or ".ipp" or ".ixx" => "source.cpp",
			".glsl" or ".vert" or ".frag" or ".geom" or ".comp" or ".tesc" or ".tese" or ".usf" or ".ush" or ".fx" => "source.hlsl",
			".toml" or ".cfg" or ".conf" => "source.ini",
			".cdf" => "source.cdf",
			".axaml" or ".xaml" or ".csproj" or ".props" or ".targets" or ".vcxproj" or ".natvis" => "text.xml",
			_ => Grammars.ScopeForExtension(extension),
		};
	}

	private static PreviewContent TooLarge(string what, long total) =>
		Message($"{Fmt.Bytes((ulong)total)}", $"This {what} is larger than Loaf previews ({Fmt.Bytes(kMaxRead)}). Open it in its own app.", "\uE7BA");

	private static PreviewContent Message(string facts, string message, string icon) =>
		new() { Mode = "message", Facts = facts, Message = message, MessageIcon = icon };

	// Text ----------------------------------------------------------------------------------------------------------

	private static bool LooksLikeText(byte[] data)
	{
		if (data.Length >= 2 && ((data[0] == 0xFF && data[1] == 0xFE) || (data[0] == 0xFE && data[1] == 0xFF)))
		{
			return true;
		}

		var sample = Math.Min(data.Length, 8000);
		var control = 0;

		for (var index = 0; index < sample; index++)
		{
			var value = data[index];

			if (value == 0)
			{
				return false;
			}

			if (value < 0x20 && value is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0C or 0x1B))
			{
				control++;
			}
		}

		return control * 20 < sample + 1;
	}

	private static PreviewContent Text(string name, byte[] data, long total)
	{
		var shown = Math.Min(data.Length, kMaxText);
		using var reader = new StreamReader(new MemoryStream(data, 0, shown), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
		var text = reader.ReadToEnd();
		var lines = 1;

		foreach (var character in text)
		{
			if (character == '\n')
			{
				lines++;
			}
		}

		var truncated = shown < total;
		var language = Grammars.LanguageName(ScopeFor(name)) ?? "Text";

		return new PreviewContent
		{
			Mode = "text",
			Text = text,
			Scope = ScopeFor(name),
			IsTruncated = truncated,
			Facts = $"{language} · {lines:N0} lines{(truncated ? " shown" : "")} · {Fmt.Bytes((ulong)total)}",
		};
	}

	private static PreviewContent Hex(byte[] data, long total, string what = "Binary")
	{
		var shown = Math.Min(data.Length, kMaxHex);
		var text = new StringBuilder(shown * 4 + 64);

		for (var row = 0; row < shown; row += 16)
		{
			text.Append(row.ToString("X8")).Append("  ");

			for (var column = 0; column < 16; column++)
			{
				text.Append(row + column < shown ? data[row + column].ToString("X2") : "  ");
				text.Append(column == 7 ? "  " : " ");
			}

			text.Append(" |");

			for (var column = 0; column < 16 && row + column < shown; column++)
			{
				var value = data[row + column];
				text.Append(value is >= 0x20 and < 0x7F ? (char)value : '.');
			}

			text.Append("|\n");
		}

		if (shown < total)
		{
			text.Append($"\n… the first {Fmt.Bytes((ulong)shown)} of {Fmt.Bytes((ulong)total)}");
		}

		return new PreviewContent { Mode = "text", Text = text.ToString(), Facts = $"{what} · {Fmt.Bytes((ulong)total)} · hex" };
	}

	// Pictures ------------------------------------------------------------------------------------------------------

	private static PreviewContent Picture(string extension, byte[] data, long total)
	{
		var bitmap = new Bitmap(new MemoryStream(data));
		return Shown(bitmap, Label(extension), total);
	}

	private static PreviewContent Shown(Bitmap bitmap, string label, long total, IReadOnlyList<PreviewFact>? details = null) => new()
	{
		Mode = "image",
		Image = bitmap,
		Details = details ?? [],
		Facts = $"{label} · {bitmap.PixelSize.Width:N0} × {bitmap.PixelSize.Height:N0} · {Fmt.Bytes((ulong)total)}",
	};

	/// <summary>Truevision TGA: uncompressed and run-length colour and greyscale images, the kinds game tools write.</summary>
	private static PreviewContent Targa(byte[] data, long total)
	{
		int id_length = data[0], map_type = data[1], type = data[2];
		int width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(12)), height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(14));
		int depth = data[16], descriptor = data[17];
		var facts = $"TGA · {width:N0} × {height:N0} · {depth}-bit · {Fmt.Bytes((ulong)total)}";

		if (map_type != 0 || type is not (2 or 3 or 10 or 11) || depth is not (8 or 15 or 16 or 24 or 32) || width == 0 || height == 0)
		{
			return Message(facts, "Colour-mapped TGA pictures have no preview yet.", "\uEB9F");
		}

		var size = depth == 15 ? 2 : depth / 8;
		var alpha_bits = descriptor & 0x0F;
		var top_down = (descriptor & 0x20) != 0;
		var pixels = new byte[width * height * 4];
		var count = width * height;
		var offset = 18 + id_length;
		var index = 0;
		var any_alpha = false;

		void Put(int at, int from)
		{
			var x = at % width;
			var y = at / width;
			var row = top_down ? y : height - 1 - y;
			var target = (row * width + x) * 4;
			byte b, g, r, a = 255;

			switch (size)
			{
				case 1:
					b = g = r = data[from];
					break;
				case 2:
					var value = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(from));
					r = (byte)(((value >> 10) & 0x1F) * 255 / 31);
					g = (byte)(((value >> 5) & 0x1F) * 255 / 31);
					b = (byte)((value & 0x1F) * 255 / 31);
					a = alpha_bits > 0 && (value & 0x8000) == 0 ? (byte)0 : (byte)255;
					break;
				default:
					b = data[from];
					g = data[from + 1];
					r = data[from + 2];
					a = size == 4 && alpha_bits > 0 ? data[from + 3] : (byte)255;
					break;
			}

			any_alpha |= a != 0;
			pixels[target] = b;
			pixels[target + 1] = g;
			pixels[target + 2] = r;
			pixels[target + 3] = a;
		}

		if (type >= 9)
		{
			while (index < count)
			{
				var header = data[offset++];
				var run = (header & 0x7F) + 1;

				if ((header & 0x80) != 0)
				{
					for (var step = 0; step < run && index < count; step++)
					{
						Put(index++, offset);
					}

					offset += size;
				}
				else
				{
					for (var step = 0; step < run && index < count; step++)
					{
						Put(index++, offset);
						offset += size;
					}
				}
			}
		}
		else
		{
			for (; index < count; index++)
			{
				Put(index, offset + index * size);
			}
		}

		// An alpha channel that is all zero was never painted: show the colours rather than nothing.
		if (!any_alpha)
		{
			for (var at = 3; at < pixels.Length; at += 4)
			{
				pixels[at] = 255;
			}
		}

		var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);

		using (var buffer = bitmap.Lock())
		{
			for (var row = 0; row < height; row++)
			{
				Marshal.Copy(pixels, row * width * 4, buffer.Address + row * buffer.RowBytes, width * 4);
			}
		}

		return Shown(bitmap, $"TGA {depth}-bit", total);
	}

	/// <summary>DirectDraw Surface: what the header says, since block-compressed textures need a GPU decoder.</summary>
	private static PreviewContent DirectDrawSurface(byte[] data, long total)
	{
		if (data.Length < 128 || Encoding.ASCII.GetString(data, 0, 4) != "DDS ")
		{
			return Hex(data, total);
		}

		var height = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12));
		var width = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16));
		var depth = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(24));
		var mips = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28)));
		var four_cc = Encoding.ASCII.GetString(data, 84, 4).TrimEnd('\0');
		var format = four_cc switch
		{
			"DXT1" => "BC1",
			"DXT3" => "BC2",
			"DXT5" => "BC3",
			"ATI1" or "BC4U" => "BC4",
			"ATI2" or "BC5U" => "BC5",
			"DX10" when data.Length >= 148 => DxgiName(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(128))),
			"" => $"{BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(88))}-bit uncompressed",
			_ => four_cc,
		};

		var details = new List<PreviewFact>
		{
			new("Size", $"{width:N0} × {height:N0}{(depth > 1 ? $" × {depth}" : "")}"),
			new("Format", format),
			new("Mip levels", mips.ToString()),
		};

		return new PreviewContent
		{
			Mode = "model",
			Details = details,
			Facts = $"DDS · {width:N0} × {height:N0} · {format} · {Fmt.Bytes((ulong)total)}",
			Message = "DDS textures are described here; Loaf doesn't draw them yet.",
			MessageIcon = "\uEB9F",
		};
	}

	private static string DxgiName(uint format) => format switch
	{
		28 or 29 => "R8G8B8A8",
		87 or 91 => "B8G8R8A8",
		71 or 72 => "BC1",
		74 or 75 => "BC2",
		77 or 78 => "BC3",
		80 or 81 => "BC4",
		83 or 84 => "BC5",
		95 or 96 => "BC6H",
		98 or 99 => "BC7",
		10 => "R16G16B16A16 float",
		2 => "R32G32B32A32 float",
		_ => $"DXGI {format}",
	};

	private static PreviewContent Photoshop(byte[] data, long total)
	{
		if (data.Length < 26 || Encoding.ASCII.GetString(data, 0, 4) != "8BPS")
		{
			return Hex(data, total);
		}

		var channels = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(12));
		var height = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(14));
		var width = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(18));
		var depth = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(22));
		var mode = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(24)) switch
		{
			0 => "Bitmap", 1 => "Greyscale", 2 => "Indexed", 3 => "RGB", 4 => "CMYK", 7 => "Multichannel", 8 => "Duotone", 9 => "Lab", _ => "Unknown",
		};

		return new PreviewContent
		{
			Mode = "model",
			Facts = $"Photoshop · {width:N0} × {height:N0} · {Fmt.Bytes((ulong)total)}",
			Details = [new("Size", $"{width:N0} × {height:N0}"), new("Colour", $"{mode}, {channels} channel(s)"), new("Depth", $"{depth}-bit")],
			Message = "Photoshop documents are described here; open it in Photoshop to see the layers.",
			MessageIcon = "\uEB9F",
		};
	}

	// Models --------------------------------------------------------------------------------------------------------

	/// <summary>A glTF model: what it holds, and the textures packed inside it.</summary>
	private static PreviewContent Gltf(string extension, byte[] data, long total)
	{
		ReadOnlyMemory<byte> json;
		ReadOnlyMemory<byte> binary = default;

		if (extension == ".glb")
		{
			if (data.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0x46546C67)
			{
				return Hex(data, total);
			}

			var offset = 12;
			json = default;

			while (offset + 8 <= data.Length)
			{
				var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
				var type = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
				var chunk = new ReadOnlyMemory<byte>(data, offset + 8, Math.Min(length, data.Length - offset - 8));

				if (type == 0x4E4F534A)
				{
					json = chunk;
				}
				else if (type == 0x004E4942)
				{
					binary = chunk;
				}

				offset += 8 + length;
			}
		}
		else
		{
			json = data;
		}

		using var document = JsonDocument.Parse(json);
		var root = document.RootElement;

		int Count(string name) => root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : 0;

		var accessors = root.TryGetProperty("accessors", out var accessor_list) ? accessor_list : default;
		long vertices = 0, triangles = 0;
		var primitives = 0;
		double[] low = [double.MaxValue, double.MaxValue, double.MaxValue], high = [double.MinValue, double.MinValue, double.MinValue];

		long AccessorCount(int index) =>
			accessors.ValueKind == JsonValueKind.Array && index < accessors.GetArrayLength() && accessors[index].TryGetProperty("count", out var count)
				? count.GetInt64()
				: 0;

		if (root.TryGetProperty("meshes", out var meshes))
		{
			foreach (var mesh in meshes.EnumerateArray())
			{
				if (!mesh.TryGetProperty("primitives", out var list))
				{
					continue;
				}

				foreach (var primitive in list.EnumerateArray())
				{
					primitives++;
					long positions = 0;

					if (primitive.TryGetProperty("attributes", out var attributes) && attributes.TryGetProperty("POSITION", out var position) &&
						accessors.ValueKind == JsonValueKind.Array && position.GetInt32() < accessors.GetArrayLength())
					{
						var index = position.GetInt32();
						positions = AccessorCount(index);
						vertices += positions;
						var item = accessors[index];

						if (item.TryGetProperty("min", out var min) && item.TryGetProperty("max", out var max) && min.GetArrayLength() >= 3 && max.GetArrayLength() >= 3)
						{
							for (var axis = 0; axis < 3; axis++)
							{
								low[axis] = Math.Min(low[axis], min[axis].GetDouble());
								high[axis] = Math.Max(high[axis], max[axis].GetDouble());
							}
						}
					}

					var mode = primitive.TryGetProperty("mode", out var mode_value) ? mode_value.GetInt32() : 4;

					if (mode == 4)
					{
						triangles += (primitive.TryGetProperty("indices", out var indices) ? AccessorCount(indices.GetInt32()) : positions) / 3;
					}
				}
			}
		}

		var details = new List<PreviewFact>();

		if (root.TryGetProperty("asset", out var asset) && asset.TryGetProperty("generator", out var generator))
		{
			details.Add(new("Made by", generator.GetString() ?? ""));
		}

		details.Add(new("Meshes", $"{Count("meshes"):N0} ({primitives:N0} primitives)"));
		details.Add(new("Vertices", vertices.ToString("N0")));
		details.Add(new("Triangles", triangles.ToString("N0")));

		if (low[0] <= high[0])
		{
			details.Add(new("Size", $"{high[0] - low[0]:0.###} × {high[1] - low[1]:0.###} × {high[2] - low[2]:0.###}"));
		}

		details.Add(new("Nodes", Count("nodes").ToString("N0")));
		details.Add(new("Materials", Names(root, "materials")));
		details.Add(new("Textures", Count("textures").ToString("N0")));

		if (Count("animations") > 0)
		{
			details.Add(new("Animations", Names(root, "animations")));
		}

		if (Count("skins") > 0)
		{
			details.Add(new("Skins", Count("skins").ToString("N0")));
		}

		var images = PackedImages(root, binary);

		return new PreviewContent
		{
			Mode = "model",
			Details = details,
			Images = images,
			Facts = $"{(extension == ".glb" ? "glTF binary" : "glTF")} · {Count("meshes"):N0} mesh(es) · {triangles:N0} triangles · {Fmt.Bytes((ulong)total)}",
			Message = images.Count == 0 && Count("images") > 0 ? "Its textures are separate files beside it." : "",
			MessageIcon = "\uF158",
		};
	}

	private static string Names(JsonElement root, string list)
	{
		if (!root.TryGetProperty(list, out var items) || items.GetArrayLength() == 0)
		{
			return "0";
		}

		var names = items.EnumerateArray()
			.Select(item => item.TryGetProperty("name", out var name) ? name.GetString() : null)
			.Where(name => !string.IsNullOrEmpty(name))
			.Take(6)
			.ToList();

		var count = items.GetArrayLength();
		return names.Count == 0 ? count.ToString("N0") : $"{count:N0}: {string.Join(", ", names)}{(count > names.Count ? ", …" : "")}";
	}

	private static List<PreviewImage> PackedImages(JsonElement root, ReadOnlyMemory<byte> binary)
	{
		var found = new List<PreviewImage>();

		if (!root.TryGetProperty("images", out var images))
		{
			return found;
		}

		var views = root.TryGetProperty("bufferViews", out var view_list) ? view_list : default;
		var number = 0;

		foreach (var image in images.EnumerateArray())
		{
			number++;

			if (found.Count >= kMaxPackedImages)
			{
				break;
			}

			byte[]? bytes = null;

			if (image.TryGetProperty("bufferView", out var view_index) && views.ValueKind == JsonValueKind.Array && !binary.IsEmpty)
			{
				var view = views[view_index.GetInt32()];
				var offset = view.TryGetProperty("byteOffset", out var start) ? start.GetInt32() : 0;
				var length = view.GetProperty("byteLength").GetInt32();

				if (offset + length <= binary.Length)
				{
					bytes = binary.Slice(offset, length).ToArray();
				}
			}
			else if (image.TryGetProperty("uri", out var uri) && uri.GetString() is { } text && text.StartsWith("data:", StringComparison.Ordinal))
			{
				var comma = text.IndexOf(',');
				bytes = comma > 0 ? Convert.FromBase64String(text[(comma + 1)..]) : null;
			}

			if (bytes is null)
			{
				continue;
			}

			try
			{
				var full = new Bitmap(new MemoryStream(bytes));
				var size = full.PixelSize;
				full.Dispose();
				var thumbnail = Bitmap.DecodeToWidth(new MemoryStream(bytes), Math.Min(220, size.Width));
				var name = image.TryGetProperty("name", out var image_name) && image_name.GetString() is { Length: > 0 } given ? given : $"Image {number}";
				found.Add(new PreviewImage(name, thumbnail, $"{size.Width} × {size.Height} · {Fmt.Bytes((ulong)bytes.Length)}"));
			}
			catch (Exception exception) when (exception is not OutOfMemoryException)
			{
				// A format Skia can't read, such as KTX2: its name is still in the details.
			}
		}

		return found;
	}

	// Audio ---------------------------------------------------------------------------------------------------------

	private static PreviewContent Wave(byte[] data, long total)
	{
		if (data.Length < 12 || Encoding.ASCII.GetString(data, 0, 4) != "RIFF" || Encoding.ASCII.GetString(data, 8, 4) != "WAVE")
		{
			return Hex(data, total);
		}

		int format = 0, channels = 0, rate = 0, bits = 0, align = 0, data_offset = -1, data_length = 0;
		var offset = 12;

		while (offset + 8 <= data.Length)
		{
			var id = Encoding.ASCII.GetString(data, offset, 4);
			var length = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4)), (uint)(data.Length - offset - 8));

			if (id == "fmt ")
			{
				format = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 8));
				channels = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 10));
				rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 12));
				align = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 20));
				bits = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 22));

				if (format == 0xFFFE && length >= 26)
				{
					format = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 32));
				}
			}
			else if (id == "data")
			{
				data_offset = offset + 8;
				data_length = length;
			}

			offset += 8 + length + (length & 1);
		}

		if (data_offset < 0 || channels == 0 || rate == 0 || align == 0)
		{
			return Message($"WAV · {Fmt.Bytes((ulong)total)}", "This WAV file has no sound data Loaf can read.", "\uE8D6");
		}

		var frames = data_length / align;
		var seconds = (double)frames / rate;
		var peaks = Peaks(data, data_offset, frames, align, bits, format);
		var kind = format switch { 1 => "PCM", 3 => "float", 2 => "ADPCM", 6 => "A-law", 7 => "µ-law", _ => $"format {format}" };

		return new PreviewContent
		{
			Mode = "audio",
			Peaks = peaks,
			Facts = $"WAV · {Duration(seconds)} · {Fmt.Bytes((ulong)total)}",
			Details =
			[
				new("Length", Duration(seconds)),
				new("Channels", channels == 1 ? "Mono" : channels == 2 ? "Stereo" : channels.ToString()),
				new("Sample rate", $"{rate / 1000.0:0.###} kHz"),
				new("Samples", $"{bits}-bit {kind}"),
			],
			Message = peaks is null ? "Loaf draws waveforms for PCM and float WAV files." : "",
			MessageIcon = "\uE8D6",
		};
	}

	/// <summary>The first channel's lowest and highest level in each column of the waveform.</summary>
	private static float[]? Peaks(byte[] data, int start, int frames, int align, int bits, int format)
	{
		Func<int, float>? read = (format, bits) switch
		{
			(1, 8) => at => (data[at] - 128) / 128f,
			(1, 16) => at => BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(at)) / 32768f,
			(1, 24) => at => ((data[at] | (data[at + 1] << 8) | (data[at + 2] << 16)) << 8 >> 8) / 8388608f,
			(1, 32) => at => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at)) / 2147483648f,
			(3, 32) => at => BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(at)),
			_ => null,
		};

		if (read is null || frames == 0)
		{
			return null;
		}

		var columns = Math.Min(kPeakColumns, frames);
		var peaks = new float[columns * 2];

		for (var column = 0; column < columns; column++)
		{
			var first = (long)column * frames / columns;
			var last = Math.Max(first + 1, (long)(column + 1) * frames / columns);
			var step = Math.Max(1, (last - first) / 256);
			float low = 0, high = 0;

			for (var frame = first; frame < last; frame += step)
			{
				var value = Math.Clamp(read(start + (int)frame * align), -1f, 1f);
				low = Math.Min(low, value);
				high = Math.Max(high, value);
			}

			peaks[column * 2] = low;
			peaks[column * 2 + 1] = high;
		}

		return peaks;
	}

	private static PreviewContent Ogg(byte[] data, long total)
	{
		if (data.Length < 64 || Encoding.ASCII.GetString(data, 0, 4) != "OggS")
		{
			return Hex(data, total);
		}

		var packet = 27 + data[26];
		string codec;
		int channels, rate, granule_rate, skip = 0;

		if (packet + 16 <= data.Length && data[packet] == 1 && Encoding.ASCII.GetString(data, packet + 1, 6) == "vorbis")
		{
			codec = "Vorbis";
			channels = data[packet + 11];
			rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(packet + 12));
			granule_rate = rate;
		}
		else if (packet + 16 <= data.Length && Encoding.ASCII.GetString(data, packet, 8) == "OpusHead")
		{
			codec = "Opus";
			channels = data[packet + 9];
			skip = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(packet + 10));
			rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(packet + 12));
			granule_rate = 48000;
		}
		else
		{
			return Message($"Ogg · {Fmt.Bytes((ulong)total)}", "An Ogg file with a codec Loaf doesn't know.", "\uE8D6");
		}

		var details = new List<PreviewFact> { new("Codec", codec), new("Channels", channels == 1 ? "Mono" : channels == 2 ? "Stereo" : channels.ToString()) };

		if (rate > 0)
		{
			details.Add(new("Sample rate", $"{rate / 1000.0:0.###} kHz"));
		}

		var length = "";

		if (data.LongLength == total)
		{
			for (var at = data.Length - 14; at >= 0; at--)
			{
				if (data[at] == 'O' && data[at + 1] == 'g' && data[at + 2] == 'g' && data[at + 3] == 'S')
				{
					var granule = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(at + 6));
					length = Duration(Math.Max(0, granule - skip) / (double)granule_rate);
					details.Insert(0, new("Length", length));
					break;
				}
			}
		}

		return new PreviewContent
		{
			Mode = "audio",
			Details = details,
			Facts = $"Ogg {codec}{(length.Length > 0 ? $" · {length}" : "")} · {Fmt.Bytes((ulong)total)}",
			Message = "Loaf draws waveforms for WAV files. Open this one in a player to hear it.",
			MessageIcon = "\uE8D6",
		};
	}

	private static PreviewContent Flac(byte[] data, long total)
	{
		if (data.Length < 42 || Encoding.ASCII.GetString(data, 0, 4) != "fLaC")
		{
			return Hex(data, total);
		}

		var info = data.AsSpan(8 + 10);
		var rate = (info[0] << 12) | (info[1] << 4) | (info[2] >> 4);
		var channels = ((info[2] >> 1) & 0x7) + 1;
		var bits = (((info[2] & 1) << 4) | (info[3] >> 4)) + 1;
		var samples = ((long)(info[3] & 0xF) << 32) | ((long)info[4] << 24) | ((long)info[5] << 16) | ((long)info[6] << 8) | info[7];
		var length = rate > 0 ? Duration(samples / (double)rate) : "";

		return new PreviewContent
		{
			Mode = "audio",
			Facts = $"FLAC · {length} · {Fmt.Bytes((ulong)total)}",
			Details =
			[
				new("Length", length),
				new("Channels", channels == 1 ? "Mono" : channels == 2 ? "Stereo" : channels.ToString()),
				new("Sample rate", $"{rate / 1000.0:0.###} kHz"),
				new("Samples", $"{bits}-bit"),
			],
			Message = "Loaf draws waveforms for WAV files. Open this one in a player to hear it.",
			MessageIcon = "\uE8D6",
		};
	}

	private static string Duration(double seconds) =>
		seconds >= 3600 ? TimeSpan.FromSeconds(seconds).ToString(@"h\:mm\:ss") : TimeSpan.FromSeconds(seconds).ToString(@"m\:ss\.f");

	private static string Label(string extension) => extension.TrimStart('.').ToUpperInvariant() switch
	{
		"JPG" or "JPEG" => "JPEG",
		var other => other,
	};
}
