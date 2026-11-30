using Avalonia.Platform.Storage;

using LocalizationResources = SemiStep.UI.Localization.Resources;

namespace SemiStep.UI.MainWindow;

/// <summary>The native picker options for opening and saving a recipe file.</summary>
internal static class RecipeFilePickerOptions
{
	public static FilePickerOpenOptions Open()
	{
		return new FilePickerOpenOptions
		{
			Title = LocalizationResources.OpenRecipeDialogTitle,
			AllowMultiple = false,
			FileTypeFilter =
			[
				new FilePickerFileType(LocalizationResources.RecipeFilesFilter) { Patterns = ["*.csv", "*.recipe"] },
				new FilePickerFileType(LocalizationResources.AllFilesFilter) { Patterns = ["*.*"] }
			]
		};
	}

	public static FilePickerSaveOptions Save(string? suggestedFileName)
	{
		return new FilePickerSaveOptions
		{
			Title = LocalizationResources.SaveRecipeDialogTitle,
			DefaultExtension = "csv",
			SuggestedFileName = suggestedFileName ?? "recipe",
			FileTypeChoices =
			[
				new FilePickerFileType(LocalizationResources.CsvFilesFilter) { Patterns = ["*.csv"] },
				new FilePickerFileType(LocalizationResources.RecipeFilesFilter) { Patterns = ["*.recipe"] }
			]
		};
	}
}
