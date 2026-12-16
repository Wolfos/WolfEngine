using Microsoft.Extensions.DependencyInjection;

namespace WolfEngine.ECS;

internal static class Ecs
{
	public static void ConfigureServices(IServiceCollection services)
	{
		services.AddSingleton<IWorldManager, WorldManager>();
	}
}
