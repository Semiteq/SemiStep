using SemiStep.Core.Configuration;

namespace SemiStep.Tests.Helpers;

/// <summary>
/// Distinct values make a dropped or cross-wired Seed, BuildRecord or mapper line mismatch one field. Numerics are
/// integers or binary fractions, so decimal conversions stay exact. Italics are <c>true</c> and Orientation is
/// non-default, so a type default cannot pass; colors are uppercase because <c>StyleColor.ToString</c> emits X2.
/// </summary>
public static class GridStyleOptionsTestData
{
	public static GridStyleOptions Distinct()
	{
		return new GridStyleOptions(
			Fonts: new GridStyleFonts(
				FontFamily: "Distinct Test Font",
				HeaderFontSize: 13,
				HeaderFontWeight: 300,
				HeaderItalic: true,
				CellFontSize: 11,
				CellFontWeight: 800,
				CellItalic: true),
			Layout: new GridStyleLayout(
				CellPaddingLeft: 6.5,
				CellPaddingTop: 4.5,
				CellPaddingRight: 7.5,
				CellPaddingBottom: 3.5,
				RowHeight: 28.5),
			Selection: new SelectionColors(
				Accent: StyleColor.Parse("#010101"),
				Weight: 0.5),
			ChangedCells: new ChangedCellColors(
				Changed: StyleColor.Parse("#030303")),
			DisabledCell: StyleColor.Parse("#050505"),
			ReadOnlyCell: StyleColor.Parse("#0F0F0F"),
			Chrome: new ChromeColors(
				Info: StyleColor.Parse("#292929"),
				Connected: StyleColor.Parse("#2A2A2A"),
				Disconnected: StyleColor.Parse("#2B2B2B"),
				PanelBackground: StyleColor.Parse("#2E2E2E"),
				PanelHeaderBackground: StyleColor.Parse("#2F2F2F"),
				SubtleBorder: StyleColor.Parse("#303030"),
				Separator: StyleColor.Parse("#313131"),
				SecondaryForeground: StyleColor.Parse("#323232"),
				GridBorder: StyleColor.Parse("#333333"),
				GridBackground: StyleColor.Parse("#343434"),
				HeaderForeground: StyleColor.Parse("#353535"),
				GridLine: StyleColor.Parse("#191919")),
			StatusBar: new StatusBarStyle(
				Background: StyleColor.Parse("#1A1A1A"),
				Foreground: StyleColor.Parse("#1B1B1B"),
				Padding: 5.5,
				FontSize: 17,
				Weight: 500,
				Italic: true),
			ValidationPanel: new ValidationPanelStyle(
				Background: StyleColor.Parse("#1C1C1C"),
				Foreground: StyleColor.Parse("#1D1D1D"),
				ErrorColor: StyleColor.Parse("#1E1E1E"),
				WarningColor: StyleColor.Parse("#1F1F1F"),
				MaxHeight: 150.5),
			Execution: new ExecutionPalette(
				Running: StyleColor.Parse("#202020"),
				RunningWeight: 0.75,
				PastWeight: 0.25),
			Loop: new LoopPalette(
				Color: StyleColor.Parse("#212121"),
				Depth1Weight: 0.125,
				Depth2Weight: 0.375,
				Depth3Weight: 0.625),
			Orientation: GridOrientation.ColumnsAsSteps);
	}
}
