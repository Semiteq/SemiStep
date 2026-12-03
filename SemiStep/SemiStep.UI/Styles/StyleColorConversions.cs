using Avalonia.Media;

using SemiStep.Core.Configuration;

namespace SemiStep.UI.Styles;

/// <summary>Copies the A/R/G/B bytes between <see cref="StyleColor"/> and <see cref="Color"/>, no hex.</summary>
internal static class StyleColorConversions
{
	public static Color ToMediaColor(this StyleColor color)
	{
		return Color.FromArgb(color.A, color.R, color.G, color.B);
	}

	public static StyleColor ToStyleColor(this Color color)
	{
		return new StyleColor(color.A, color.R, color.G, color.B);
	}
}
