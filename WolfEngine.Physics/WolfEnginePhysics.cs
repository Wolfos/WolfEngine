using Microsoft.Extensions.DependencyInjection;

namespace WolfEngine.Physics;

/// <summary>Adds WolfEngine's physics to a host: its services and its systems.</summary>
internal static class WolfEnginePhysics
{
	/// <summary>
	/// Registers the physics systems a host runs, <see cref="RigidbodySystem"/> and
	/// <see cref="CharacterControllerSystem"/>, and the services gameplay takes: <see cref="IPhysicsQueries"/>,
	/// <see cref="IPhysicsSensors"/> and <see cref="ICharacterControllerService"/>, all singletons.
	/// </summary>
	/// <remarks>
	/// The editor, the standalone runtime and the gameplay test harness call this, and gameplay resolves the services
	/// through them. Disposing the provider shuts the physics down.
	/// </remarks>
	internal static void ConfigureServices(IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		services.AddSingleton<RigidbodySystem>();
		services.AddSingleton<CharacterControllerSystem>();
		services.AddSingleton<PhysicsQueryService>();
		services.AddSingleton<IPhysicsQueries>(provider => provider.GetRequiredService<PhysicsQueryService>());
		services.AddSingleton<PhysicsSensorService>();
		services.AddSingleton<IPhysicsSensors>(provider => provider.GetRequiredService<PhysicsSensorService>());
		services.AddSingleton<CharacterControllerService>();
		services.AddSingleton<ICharacterControllerService>(provider => provider.GetRequiredService<CharacterControllerService>());
	}
}
