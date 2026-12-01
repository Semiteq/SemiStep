using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;

using Microsoft.Extensions.Logging;

using ReactiveUI;

using SemiStep.Core.Shared;

using SemiStep.UI.Coordinator;
using SemiStep.UI.Localization;
using SemiStep.UI.MessageService;

namespace SemiStep.UI.RecipeFile;

public class RecipeFileViewModel : ReactiveObject, IDisposable
{
	private readonly RecipeCoordinator _coordinator;
	private readonly PlcUiAdapter _plcUiAdapter;
	private readonly AppFlows _appFlows;

	private readonly CompositeDisposable _disposables = [];
	private readonly ILogger<RecipeFileViewModel> _logger;
	private readonly MessagePanelViewModel _messagePanel;
	private int _takesFromPlc;

	public RecipeFileViewModel(
		RecipeCoordinator coordinator,
		PlcUiAdapter plcUiAdapter,
		RecipeEditGate editGate,
		AppFlows appFlows,
		MessagePanelViewModel messagePanel,
		ILogger<RecipeFileViewModel> logger)
	{
		_coordinator = coordinator;
		_plcUiAdapter = plcUiAdapter;
		_appFlows = appFlows;
		_messagePanel = messagePanel;
		_logger = logger;

		OpenFileInteraction = new Interaction<Unit, string?>();
		SaveFileInteraction = new Interaction<string?, string?>();
		UnsavedChangesInteraction = new Interaction<Unit, UnsavedChangesChoice>();

		var canEdit = editGate.CanEditRecipe;

		SaveRecipeCommand = ReactiveCommand.CreateFromTask(SaveRecipeAsync);
		SaveAsRecipeCommand = ReactiveCommand.CreateFromTask(SaveAsRecipeAsync);
		var canReplace = canEdit.CombineLatest(
			SaveRecipeCommand.IsExecuting,
			SaveAsRecipeCommand.IsExecuting,
			(editable, saving, savingAs) => editable && !saving && !savingAs);
		LoadRecipeCommand = ReactiveCommand.CreateFromTask(LoadRecipeAsync, canReplace);
		NewRecipeCommand = ReactiveCommand.CreateFromTask(NewRecipeAsync, canReplace);

		SaveRecipeCommand.ReportThrownExceptions(_messagePanel, _logger, new LocalizedText(nameof(Resources.SaveFailed)))
			.DisposeWith(_disposables);

		SaveAsRecipeCommand.ReportThrownExceptions(_messagePanel, _logger, new LocalizedText(nameof(Resources.SaveAsFailed)))
			.DisposeWith(_disposables);

		LoadRecipeCommand.ReportThrownExceptions(_messagePanel, _logger, new LocalizedText(nameof(Resources.LoadFailed)))
			.DisposeWith(_disposables);

		NewRecipeCommand.ReportThrownExceptions(_messagePanel, _logger, new LocalizedText(nameof(Resources.NewRecipeFailed)))
			.DisposeWith(_disposables);

		_coordinator.PlcRecipeTaken += OnPlcRecipeTaken;
		_disposables.Add(Disposable.Create(() => _coordinator.PlcRecipeTaken -= OnPlcRecipeTaken));
	}

	public Interaction<Unit, string?> OpenFileInteraction { get; }

	public Interaction<string?, string?> SaveFileInteraction { get; }

	public Interaction<Unit, UnsavedChangesChoice> UnsavedChangesInteraction { get; }

	public ReactiveCommand<Unit, bool> SaveRecipeCommand { get; }

	public ReactiveCommand<Unit, bool> SaveAsRecipeCommand { get; }

	public ReactiveCommand<Unit, Unit> LoadRecipeCommand { get; }

	public ReactiveCommand<Unit, Unit> NewRecipeCommand { get; }

	public string? CurrentFilePath
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	/// <summary>The recipe was taken from the PLC and has no file until a Save As, New or Open succeeds.</summary>
	public bool IsTakenFromPlc
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public void Dispose()
	{
		_disposables.Dispose();
		GC.SuppressFinalize(this);
	}

	/// <summary>Applies the answer to the unsaved-changes dialog; true when the caller may drop the recipe.</summary>
	public async Task<bool> ResolveUnsavedChangesAsync(UnsavedChangesChoice choice)
	{
		return choice switch
		{
			UnsavedChangesChoice.Save => await SaveBeforeDiscardAsync() && !_coordinator.IsDirty,
			UnsavedChangesChoice.DontSave => true,
			_ => false
		};
	}

	/// <summary>Asks before a dirty recipe is dropped; true when the caller may drop it.</summary>
	public async Task<bool> ConfirmDiscardAsync()
	{
		if (!_coordinator.IsDirty)
		{
			return true;
		}

		UnsavedChangesChoice choice;
		using (_appFlows.ShowDialog())
		{
			choice = await UnsavedChangesInteraction.Handle(Unit.Default);
		}

		return await ResolveUnsavedChangesAsync(choice);
	}

	private async Task<bool> SaveBeforeDiscardAsync()
	{
		var saveAlreadyInFlight = await SaveRecipeCommand.IsExecuting.FirstAsync();
		if (saveAlreadyInFlight)
		{
			return false;
		}

		try
		{
			return await SaveRecipeCommand.Execute();
		}
		catch (Exception)
		{
			// The command's ThrownExceptions pipeline already reports the failure.
			return false;
		}
	}

	private async Task<bool> SaveRecipeAsync()
	{
		using var flow = _appFlows.Begin();
		return CurrentFilePath is not null ? await SaveToFileAsync(CurrentFilePath) : await SaveAsRecipeAsync();
	}

	private async Task<bool> SaveAsRecipeAsync()
	{
		using var flow = _appFlows.Begin();
		var suggestedName = CurrentFilePath is not null
			? Path.GetFileNameWithoutExtension(CurrentFilePath)
			: null;

		string? filePath;
		using (_appFlows.ShowDialog())
		{
			filePath = await SaveFileInteraction.Handle(suggestedName);
		}

		return filePath is not null && await SaveToFileAsync(filePath);
	}

	/// <summary>A take that lands during the write keeps the taken recipe untitled.</summary>
	private async Task<bool> SaveToFileAsync(string filePath)
	{
		var takesBefore = _takesFromPlc;
		var result = await _coordinator.SaveRecipeAsync(filePath);

		if (result.IsFailed)
		{
			_messagePanel.ReportFailure(result, Resources.SaveRecipeFailed);

			return false;
		}

		if (_takesFromPlc == takesBefore)
		{
			SetFile(filePath);
		}

		_messagePanel.ReportSuccess(
			string.Format(CultureInfo.InvariantCulture, Resources.SavedFormat, Path.GetFileName(filePath)));

		return true;
	}

	private async Task LoadRecipeAsync()
	{
		using var flow = _appFlows.Begin();
		if (!await ConfirmDiscardAsync() || IsBlockedByRunningRecipe())
		{
			return;
		}

		string? filePath;
		using (_appFlows.ShowDialog())
		{
			filePath = await OpenFileInteraction.Handle(Unit.Default);
		}

		if (filePath is null || IsBlockedByRunningRecipe())
		{
			return;
		}

		var result = await _coordinator.LoadRecipeAsync(filePath);
		if (result.IsFailed)
		{
			_messagePanel.ReportFailure(result);

			return;
		}

		SetFile(filePath);

		if (result.Successes.OfType<Warning>().Any())
		{
			_messagePanel.ReportWarnings(result);
		}
		else
		{
			_messagePanel.ReportSuccess(
				string.Format(CultureInfo.InvariantCulture, Resources.LoadedFormat, Path.GetFileName(filePath)));
		}
	}

	private async Task NewRecipeAsync()
	{
		using var flow = _appFlows.Begin();
		if (!await ConfirmDiscardAsync() || IsBlockedByRunningRecipe())
		{
			return;
		}

		var result = _coordinator.NewRecipe();

		if (result.IsFailed)
		{
			_messagePanel.ReportFailure(result);

			return;
		}

		SetFile(null);
	}

	private void OnPlcRecipeTaken()
	{
		_takesFromPlc++;
		CurrentFilePath = null;
		IsTakenFromPlc = true;
	}

	private void SetFile(string? filePath)
	{
		CurrentFilePath = filePath;
		IsTakenFromPlc = false;
	}

	/// <summary>Reports a run that started while a New or Open dialog was open; true stops the action.</summary>
	private bool IsBlockedByRunningRecipe()
	{
		if (!_plcUiAdapter.IsRecipeActive)
		{
			return false;
		}

		_logger.LogInformation("New or Open stopped: a recipe run started while its dialog was open");
		_messagePanel.ReportWarning(Resources.RunBlocksOpenOrNew);

		return true;
	}
}
