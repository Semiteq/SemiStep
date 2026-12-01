using Microsoft.Extensions.DependencyInjection;

using SemiStep.Core.Configuration;
using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Plc.Sync.Ownership;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc.S7;

public static class S7Di
{
	public static IServiceCollection AddS7(this IServiceCollection services)
	{
		services.AddSingleton<IPlcSyncOwnership, FileSyncOwnership>();
		services.AddSingleton(_ => new S7Driver(S7Driver.TransportDeadline));
		services.AddSingleton<IS7Transport>(sp => sp.GetRequiredService<S7Driver>());
		services.AddSingleton<IS7Driver>(sp => sp.GetRequiredService<S7Driver>());
		services.AddSingleton<RecipeConverter>();
		services.AddSingleton(sp =>
		{
			var layout = sp.GetRequiredService<PlcConfiguration>().Layout;
			var registry = sp.GetRequiredService<RecipeMetadataRegistry>();
			return new ArrayCodec(layout.IntDb, layout.FloatDb, layout.StringDb, registry.GetStringMaxLength());
		});
		services.AddSingleton<PlcTransactionExecutor>();
		services.AddSingleton<PlcSyncCoordinator>();
		services.AddSingleton<IPlcSyncService>(sp => sp.GetRequiredService<PlcSyncCoordinator>());
		services.AddSingleton<PlcExecutionMonitor>();
		services.AddSingleton<S7Service>();
		services.AddSingleton<IS7Connection>(sp => sp.GetRequiredService<S7Service>());
		services.AddSingleton<IS7Reader>(sp => sp.GetRequiredService<S7Service>());
		services.AddSingleton<IS7ExecutionStream>(sp => sp.GetRequiredService<S7Service>());

		services.AddSingleton(sp => sp.GetRequiredService<AppConfiguration>().PlcConfiguration);
		services.AddSingleton(sp => sp.GetRequiredService<AppConfiguration>().PlcConfiguration.ProtocolSettings);
		return services;
	}

	/// <summary>
	/// The order of <see cref="PlcLifecycleManager.DisableSync"/>: a started recipe write ends, the PLC
	/// disconnects, and only then the container disposes the rest and the sync ownership lease is released.
	/// </summary>
	public static async ValueTask DisposeInShutdownOrderAsync<TProvider>(this TProvider provider)
		where TProvider : IServiceProvider, IAsyncDisposable
	{
		try
		{
			if (provider.GetService<PlcSyncCoordinator>() is { } syncCoordinator)
			{
				await syncCoordinator.DisposeAsync();
			}

			if (provider.GetService<IS7Connection>() is { } connection)
			{
				await connection.DisposeAsync();
			}
		}
		finally
		{
			await provider.DisposeAsync();
		}
	}
}
