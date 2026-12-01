using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;

using Avalonia.Headless.XUnit;

using AwesomeAssertions;

using SemiStep.Core.Plc.State;
using SemiStep.Tests.UI.Helpers;
using SemiStep.UI.MainWindow;

using Xunit;

namespace SemiStep.Tests.UI;

[Trait("Component", "UI")]
[Trait("Area", "MainWindow")]
[Trait("Category", "Unit")]
public sealed class MainWindowViewModelSyncStateTests : IAsyncLifetime
{
	private readonly UIFixture _fixture = new();
	private MainWindowViewModel _viewModel = null!;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_viewModel = _fixture.CreateMainWindowViewModel();
	}

	public ValueTask DisposeAsync()
	{
		_viewModel.Dispose();
		return _fixture.DisposeAsync();
	}

	[AvaloniaTheory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public void IsSyncEnabled_FollowsTheSyncService_WhateverTheLink(bool isSyncEnabled, bool isConnected)
	{
		_fixture.PlcSyncService.SetSyncEnabled(isSyncEnabled);
		_fixture.S7Service.IsConnected = isConnected;

		_viewModel.IsSyncEnabled.Should().Be(isSyncEnabled);
	}

	[AvaloniaFact]
	public async Task IsSyncEnabled_StaysOn_WhileConnecting()
	{
		_fixture.PlcSyncService.SetSyncEnabled(true);
		_fixture.S7Service.IsConnected = false;
		var connecting = WaitForConnectingSnapshotAsync();
		_fixture.PlcSyncService.PushPlcState(
			new PlcSessionSnapshot(PlcConnectionState.Connecting, PlcSyncStatus.Idle, IsSyncEnabled: true));

		await connecting;

		_viewModel.IsSyncEnabled.Should().BeTrue("connecting is still sync on");
	}

	[AvaloniaFact]
	public async Task RaiseConnectionStateProperties_OnConnectingSnapshot_RaisesIsSyncEnabled()
	{
		var raised = new List<string>();
		_viewModel.PropertyChanged += (_, args) => raised.Add(args.PropertyName ?? string.Empty);

		_fixture.PlcSyncService.SetSyncEnabled(true);
		var connecting = WaitForConnectingSnapshotAsync();
		_fixture.PlcSyncService.PushPlcState(
			new PlcSessionSnapshot(PlcConnectionState.Connecting, PlcSyncStatus.Idle, IsSyncEnabled: true));

		await connecting;

		raised.Should().Contain(nameof(MainWindowViewModel.IsSyncEnabled));
	}

	/// <summary>Completes after the view model, subscribed earlier, has handled the Connecting snapshot.</summary>
	private Task WaitForConnectingSnapshotAsync()
	{
		return _fixture.PlcUiAdapter.PlcStateChanged
			.FirstAsync(snapshot => snapshot.ConnectionState == PlcConnectionState.Connecting)
			.Timeout(TimeSpan.FromSeconds(10))
			.ToTask(TestContext.Current.CancellationToken);
	}
}
