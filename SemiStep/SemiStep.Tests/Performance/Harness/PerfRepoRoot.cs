namespace SemiStep.Tests.Performance.Harness;

// Walks up from the test binary to the first directory holding `.git` or `global.json`. The .slnx in
// SemiStep/ is not a marker: it sits one level below the root.
internal static class PerfRepoRoot
{
	public static string? Find(List<string> searched)
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null)
		{
			searched.Add(directory.FullName);
			var gitEntry = Path.Combine(directory.FullName, ".git");
			var globalJson = Path.Combine(directory.FullName, "global.json");
			if (Directory.Exists(gitEntry) || File.Exists(gitEntry) || File.Exists(globalJson))
			{
				return directory.FullName;
			}

			directory = directory.Parent;
		}

		return null;
	}
}
