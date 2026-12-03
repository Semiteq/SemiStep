using System.Globalization;

namespace SemiStep.Core.Configuration;

/// <summary>
/// A grid-style color as ARGB channels. <see cref="ToString"/> writes opaque colors as uppercase <c>#RRGGBB</c>,
/// because a platform <c>Color.ToString()</c> always adds an <c>#FF</c> alpha prefix.
/// </summary>
public readonly record struct StyleColor(byte A, byte R, byte G, byte B)
{
	/// <summary>
	/// Parses a <c>#RRGGBB</c> or <c>#AARRGGBB</c> hex string. Throws <see cref="FormatException"/>
	/// naming the offending input when the value is not one of those two exact forms.
	/// </summary>
	public static StyleColor Parse(string value)
	{
		return !TryParse(value, out var color)
			? throw new FormatException(
				$"Invalid hex color: '{value}'. Expected format: '#RRGGBB' or '#AARRGGBB'.")
			: color;
	}

	/// <summary>
	/// Accepts only <c>#RRGGBB</c> (opaque) or <c>#AARRGGBB</c> in any letter case; shorthand <c>#RGB</c> and
	/// every other form return <c>false</c>.
	/// </summary>
	public static bool TryParse(string? value, out StyleColor color)
	{
		color = default;

		if (string.IsNullOrWhiteSpace(value) || value[0] != '#')
		{
			return false;
		}

		if (value.Length == 7)
		{
			if (!TryParseChannel(value, 1, out var r)
				|| !TryParseChannel(value, 3, out var g)
				|| !TryParseChannel(value, 5, out var b))
			{
				return false;
			}

			color = new StyleColor(byte.MaxValue, r, g, b);
			return true;
		}

		if (value.Length == 9)
		{
			if (!TryParseChannel(value, 1, out var a)
				|| !TryParseChannel(value, 3, out var r)
				|| !TryParseChannel(value, 5, out var g)
				|| !TryParseChannel(value, 7, out var b))
			{
				return false;
			}

			color = new StyleColor(a, r, g, b);
			return true;
		}

		return false;
	}

	public override string ToString()
	{
		return A == byte.MaxValue
			? $"#{R:X2}{G:X2}{B:X2}"
			: $"#{A:X2}{R:X2}{G:X2}{B:X2}";
	}

	// AllowHexSpecifier alone is strict: it accepts only hex digits, rejecting sign and whitespace (unlike
	// NumberStyles.HexNumber, which also permits leading/trailing whitespace). The two-char span never
	// includes the leading '#', which callers strip via the fixed indices.
	private static bool TryParseChannel(string value, int index, out byte channel)
	{
		return byte.TryParse(
			value.AsSpan(index, 2),
			NumberStyles.AllowHexSpecifier,
			CultureInfo.InvariantCulture,
			out channel);
	}
}
