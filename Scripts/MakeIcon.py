"""Draws App/Assets/Loaf.ico, the icon of Loaf.exe, its window and its installer, and App/MacOS/Loaf.icns, Loaf.app's,
from the mark App/Views/LoafLogo.cs draws in the app. Change them together. Needs Pillow: python Scripts/MakeIcon.py"""

import pathlib
import re

from PIL import Image, ImageDraw

# LoafLogo.cs's geometry and colours, in its 32 by 32 box.
LOAF = "M 3,17 C 3,9.5 8.5,5 16,5 C 23.5,5 29,9.5 29,17 L 29,22.5 C 29,24.5 27.5,26 25.5,26 L 6.5,26 C 4.5,26 3,24.5 3,22.5 Z"
CRUMB = "M 5.5,18 C 5.5,12 10,8 16,8 C 22,8 26.5,12 26.5,18 L 26.5,22 C 26.5,23 25.8,23.6 24.8,23.6 L 7.2,23.6 C 6.2,23.6 5.5,23 5.5,22 Z"
SCORES = [((9.5, 13.5), (12.5, 10)), ((14.5, 13.5), (17.5, 10)), ((19.5, 13.5), (22.5, 10))]
CRUST_TOP = (0xF4, 0xBF, 0x6E)
CRUST_BOTTOM = (0xC8, 0x78, 0x2D)
INNER = (0xFF, 0xF3, 0xDC, 0x40)
SCORE = (0xFF, 0xF3, 0xDC, 0xFF)
SCORE_WIDTH = 1.8

SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
MAC_SIZES = [16, 32, 64, 128, 256, 512, 1024]
SUPERSAMPLE = 8


def parse_path(path):
	"""Turns an M, C, L, Z path into a list of points, with each cubic flattened into short lines."""
	tokens = re.findall(r"[MCLZ]|-?\d+(?:\.\d+)?", path)
	points = []
	index = 0
	command = None

	def number():
		nonlocal index
		value = float(tokens[index])
		index += 1
		return value

	while index < len(tokens):
		if tokens[index] in "MCLZ":
			command = tokens[index]
			index += 1

			if command == "Z":
				continue

		if command in "ML":
			points.append((number(), number()))
		elif command == "C":
			start = points[-1]
			c1 = (number(), number())
			c2 = (number(), number())
			end = (number(), number())

			for step in range(1, 33):
				t = step / 32
				u = 1 - t
				points.append(tuple(
					u * u * u * start[i] + 3 * u * u * t * c1[i] + 3 * u * t * t * c2[i] + t * t * t * end[i] for i in range(2)))

	return points


def render(size):
	"""The mark at size by size, drawn large and scaled down so its edges are smooth."""
	big = size * SUPERSAMPLE
	scale = big / 32

	def place(points):
		return [(x * scale, y * scale) for x, y in points]

	loaf = place(parse_path(LOAF))
	top = min(y for _, y in loaf)
	bottom = max(y for _, y in loaf)

	# The crust's gradient runs over the loaf's own height, as the brush does over the geometry's bounds in the app.
	gradient = Image.new("RGBA", (big, big))
	gradient_draw = ImageDraw.Draw(gradient)

	for y in range(big):
		t = min(max((y - top) / (bottom - top), 0), 1)
		gradient_draw.line([(0, y), (big, y)], fill=tuple(round(a + (b - a) * t) for a, b in zip(CRUST_TOP, CRUST_BOTTOM)) + (255,))

	mask = Image.new("L", (big, big))
	ImageDraw.Draw(mask).polygon(loaf, fill=255)
	image = Image.new("RGBA", (big, big))
	image.paste(gradient, mask=mask)

	inner = Image.new("RGBA", (big, big))
	ImageDraw.Draw(inner).polygon(place(parse_path(CRUMB)), fill=INNER)
	image = Image.alpha_composite(image, inner)

	scores = Image.new("RGBA", (big, big))
	scores_draw = ImageDraw.Draw(scores)
	radius = SCORE_WIDTH * scale / 2

	for start, end in SCORES:
		start, end = place([start, end])
		scores_draw.line([start, end], fill=SCORE, width=round(SCORE_WIDTH * scale))

		for x, y in (start, end):
			scores_draw.ellipse([x - radius, y - radius, x + radius, y + radius], fill=SCORE)

	image = Image.alpha_composite(image, scores)

	return image.convert("RGBa").resize((size, size), Image.Resampling.LANCZOS).convert("RGBA")


def main():
	root = pathlib.Path(__file__).resolve().parent.parent
	output = root / "App" / "Assets" / "Loaf.ico"
	output.parent.mkdir(exist_ok=True)
	images = [render(size) for size in SIZES]
	images[-1].save(output, format="ICO", sizes=[(size, size) for size in SIZES], append_images=images[:-1])
	print(f"Wrote {output}")

	output = root / "App" / "MacOS" / "Loaf.icns"
	output.parent.mkdir(exist_ok=True)
	images = [render(size) for size in MAC_SIZES]
	images[-1].save(output, format="ICNS", append_images=images[:-1])
	print(f"Wrote {output}")


if __name__ == "__main__":
	main()
