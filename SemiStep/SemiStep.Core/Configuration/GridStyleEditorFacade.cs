using FluentResults;

using SemiStep.Core.Configuration.Loaders;
using SemiStep.Core.Configuration.Mapping;

namespace SemiStep.Core.Configuration;

/// <summary>
/// The single public Core seam for the in-app style editor. <see cref="Save"/> does not validate: colors are
/// valid by type, and the caller checks numeric ranges. See docs/architecture/grid-style-configuration.md.
/// </summary>
public sealed class GridStyleEditorFacade : IGridStyleEditorFacade
{

	public async Task<Result<GridStyleOptions>> Load(string configDir)
	{
		var loadResult = await GridStyleLoader.LoadAsync(configDir);
		return loadResult.IsFailed ? loadResult.ToResult<GridStyleOptions>() : GridStyleMapper.Map(loadResult.Value);
	}

	public async Task<Result> Save(string configDir, GridStyleOptions options)
	{
		return await GridStyleWriter.SaveAsync(configDir, options);
	}
}
