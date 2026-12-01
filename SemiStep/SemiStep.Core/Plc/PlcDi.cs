using Microsoft.Extensions.DependencyInjection;

namespace SemiStep.Core.Plc;

public static class PlcDi
{
	public static IServiceCollection AddPlc(this IServiceCollection services)
	{
		services.AddSingleton<PlcLifecycleManager>();

		return services;
	}
}
