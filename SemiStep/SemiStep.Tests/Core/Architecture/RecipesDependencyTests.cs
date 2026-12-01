using AwesomeAssertions;

using Xunit;

namespace SemiStep.Tests.Core.Architecture;

[Trait("Component", "Core")]
[Trait("Area", "Architecture")]
[Trait("Category", "Unit")]
public sealed class RecipesDependencyTests
{
	private const string PlcNamespace = "SemiStep.Core.Plc";

	[Fact]
	public void RecipesSources_ReferenceNoPlcNamespace()
	{
		var recipesDirectory = FindRecipesSourceDirectory();

		var offenders = Directory
			.EnumerateFiles(recipesDirectory, "*.cs", SearchOption.AllDirectories)
			.Where(path => File.ReadAllText(path).Contains(PlcNamespace, StringComparison.Ordinal))
			.Select(path => Path.GetRelativePath(recipesDirectory, path))
			.ToList();

		offenders.Should().BeEmpty("Plc depends on Recipes, never the other way");
	}

	private static string FindRecipesSourceDirectory()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null)
		{
			var probe = Path.Combine(directory.FullName, "SemiStep.Core", "Recipes");
			if (Directory.Exists(probe))
			{
				return probe;
			}

			directory = directory.Parent;
		}

		throw new DirectoryNotFoundException("SemiStep.Core/Recipes not found above the test output directory");
	}
}
