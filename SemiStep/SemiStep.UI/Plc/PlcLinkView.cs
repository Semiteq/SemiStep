using System.Globalization;

using SemiStep.Core.Plc.State;

using SemiStep.UI.Localization;

namespace SemiStep.UI.Plc;

public enum PlcLinkKind
{
	ExitSending,
	TakeReading,
	Disconnecting,
	SyncOff,
	Connecting,
	NoLink,
	Conflict,
	Comparing,
	SyncError,
	NotWritten,
	Connected
}

/// <summary>What the link slot shows: the dot, the bar text and the tooltip.</summary>
public sealed record PlcLinkView(PlcLinkKind Kind, string Text, string ToolTip)
{
	public bool IsGreenDot => Kind == PlcLinkKind.Connected;

	public bool IsRedDot => Kind is PlcLinkKind.NoLink or PlcLinkKind.Conflict or PlcLinkKind.SyncError;

	public bool IsHollowDot =>
		Kind is PlcLinkKind.ExitSending
			or PlcLinkKind.TakeReading
			or PlcLinkKind.Connecting
			or PlcLinkKind.Disconnecting
			or PlcLinkKind.Comparing;

	public bool IsGreyDot => Kind == PlcLinkKind.NotWritten;

	public static PlcLinkView Build(
		PlcLinkKind kind,
		PlcNotWrittenCause notWrittenCause,
		PlcLinkAddress address,
		DateTimeOffset? lastExchange,
		DateTimeOffset now)
	{
		var age = lastExchange is null ? Resources.LinkNever : FormatAge(now - lastExchange.Value);
		var text = kind switch
		{
			PlcLinkKind.ExitSending => Resources.LinkExitSending,
			PlcLinkKind.TakeReading => Resources.LinkTakeReading,
			PlcLinkKind.Disconnecting => Resources.LinkDisconnecting,
			PlcLinkKind.SyncOff => Resources.LinkSyncOff,
			PlcLinkKind.Connecting => Resources.LinkConnecting,
			PlcLinkKind.NoLink => string.Format(CultureInfo.InvariantCulture, Resources.LinkNoLinkFormat, age),
			PlcLinkKind.Conflict => Resources.LinkConflict,
			PlcLinkKind.Comparing => Resources.LinkComparing,
			PlcLinkKind.SyncError => Resources.LinkSyncError,
			PlcLinkKind.NotWritten => Resources.LinkNotWritten,
			_ => Resources.LinkConnected
		};

		if (address.IsOverride && kind != PlcLinkKind.NoLink)
		{
			text = $"{text}, {address.Host}";
		}

		var toolTip = string.Format(CultureInfo.InvariantCulture, Resources.LinkAddressFormat, address.Host, address.Port)
			+ Environment.NewLine
			+ string.Format(CultureInfo.InvariantCulture, Resources.LinkLastExchangeFormat, age);
		if (WaitHint(kind, notWrittenCause) is { } hint)
		{
			toolTip += Environment.NewLine + hint;
		}

		return new PlcLinkView(kind, text, toolTip);
	}

	private static string? WaitHint(PlcLinkKind kind, PlcNotWrittenCause notWrittenCause)
	{
		return kind switch
		{
			PlcLinkKind.Comparing => Resources.LinkComparingHint,
			PlcLinkKind.Conflict => Resources.LinkConflictHint,
			PlcLinkKind.NotWritten when NotWrittenReason(notWrittenCause) is { } reason
				=> string.Format(CultureInfo.InvariantCulture, Resources.LinkNotWrittenReasonFormat, reason),
			_ => null
		};
	}

	private static string? NotWrittenReason(PlcNotWrittenCause cause)
	{
		return cause switch
		{
			PlcNotWrittenCause.Warnings => Resources.PlcNotWrittenReasonWarnings,
			PlcNotWrittenCause.RunActive => Resources.PlcNotWrittenReasonRunActive,
			_ => null
		};
	}

	private static string FormatAge(TimeSpan age)
	{
		return age.TotalSeconds switch
		{
			>= 3600 => Resources.LinkAgeOverHour,
			>= 60 => Resources.LinkAgeOverMinute,
			>= 30 => Resources.LinkAgeOver30Seconds,
			_ => string.Format(
				CultureInfo.InvariantCulture,
				Resources.LinkAgeSecondsFormat,
				Math.Max(0, (int)age.TotalSeconds))
		};
	}
}
