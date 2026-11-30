using FluentResults;

using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Import;

namespace SemiStep.Tests.Helpers;

/// <summary>Holds every save until <see cref="Release"/>, then writes the file through the real service.</summary>
internal sealed class HeldCsvService(CsvFileSerializer csvFileSerializer)
	: CsvService(csvFileSerializer, NullLogger<CsvService>.Instance)
{
	private readonly TaskCompletionSource _saveEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

	public Task SaveEntered => _saveEntered.Task;

	public void Release()
	{
		_release.TrySetResult();
	}

	public override async Task<Result> SaveAsync(Recipe recipe, string filePath)
	{
		_saveEntered.TrySetResult();
		await _release.Task;

		return await base.SaveAsync(recipe, filePath);
	}
}
