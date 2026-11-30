using System.Globalization;

using SemiStep.UI.Localization;

namespace SemiStep.UI.Plc;

internal sealed class PlcConflictDialogViewModel(int localStepCount, int plcStepCount)
{
	public int LocalStepCount { get; } = localStepCount;

	public int PlcStepCount { get; } = plcStepCount;

	public string LocalStepCountText => FormatLocalStepCount(LocalStepCount);

	public string PlcStepCountText => FormatPlcStepCount(PlcStepCount);

	/// <summary>The conflict went stale while the dialog was open, so the dialog closes itself.</summary>
	public bool IsWithdrawn { get; private set; }

	public event Action? Withdrawn;

	public void Withdraw()
	{
		if (IsWithdrawn)
		{
			return;
		}

		IsWithdrawn = true;
		Withdrawn?.Invoke();
	}

	internal static string FormatLocalStepCount(int stepCount)
	{
		return string.Format(CultureInfo.InvariantCulture, Resources.PlcConflictLocalSteps, stepCount);
	}

	internal static string FormatPlcStepCount(int stepCount)
	{
		return string.Format(CultureInfo.InvariantCulture, Resources.PlcConflictPlcSteps, stepCount);
	}
}
