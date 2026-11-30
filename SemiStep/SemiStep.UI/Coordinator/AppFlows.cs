using System.Reactive.Disposables;

namespace SemiStep.UI.Coordinator;

/// <summary>
/// The app flow counter: one scope per operator command that can open a dialog, from its start to its end, gaps
/// between chained dialogs and native pickers included. A conflict and a close request that arrive during a flow
/// wait for the count to reach zero. UI thread only.
/// </summary>
public sealed class AppFlows
{
	private int _flows;
	private int _dialogs;
	private bool _isCloseKept;
	private bool _isShutDown;

	/// <summary>
	/// Raised when the count reaches zero and a kept close request is due; it runs before <see cref="Idle"/>.
	/// </summary>
	public event Action? KeptCloseDue;

	/// <summary>Raised when the count reaches zero and stays there after a kept close request ran.</summary>
	public event Action? Idle;

	/// <summary>False for good once the main window closed, so nothing waiting for the flows runs after it.</summary>
	public bool IsIdle => _flows == 0 && !_isShutDown;

	/// <summary>A dialog or a native picker of a flow is open.</summary>
	public bool IsDialogShown => _dialogs > 0;

	/// <summary>Starts a flow; the scope ends it, so the command ends it in a finally.</summary>
	public IDisposable Begin()
	{
		_flows++;

		return Disposable.Create(End);
	}

	/// <summary>
	/// Marks a dialog or picker as open for the scope; it counts as a flow too. A close request kept before it is
	/// dropped: the operator now has a window in front to answer.
	/// </summary>
	public IDisposable ShowDialog()
	{
		_isCloseKept = false;
		_dialogs++;
		var flow = Begin();

		return Disposable.Create(() =>
		{
			_dialogs--;
			flow.Dispose();
		});
	}

	/// <summary>
	/// A close request arrived in a flow phase with nothing in front; it runs when the count reaches zero.
	/// </summary>
	public void KeepCloseRequest()
	{
		_isCloseKept = true;
	}

	/// <summary>The main window closed: drops a kept close request and raises nothing from now on.</summary>
	public void ShutDown()
	{
		_isShutDown = true;
		_isCloseKept = false;
	}

	private void End()
	{
		if (--_flows > 0 || _isShutDown)
		{
			return;
		}

		if (_isCloseKept)
		{
			_isCloseKept = false;
			KeptCloseDue?.Invoke();
		}

		if (IsIdle)
		{
			Idle?.Invoke();
		}
	}
}
