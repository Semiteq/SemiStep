using System.Reactive;
using System.Windows.Input;

using ReactiveUI;

namespace SemiStep.UI.Reactive;

public static class CommandInvocationExtensions
{
	// Goes through ICommand, not ReactiveCommand.Execute(): it honors canExecute, blocks re-entry while running and
	// never rethrows on the caller. See docs/architecture/error-reporting.md "Invoking a command imperatively".
	public static void ExecuteIfPossible<TResult>(this ReactiveCommand<Unit, TResult> command)
	{
		ArgumentNullException.ThrowIfNull(command);

		if (((ICommand)command).CanExecute(null))
		{
			((ICommand)command).Execute(null);
		}
	}
}
