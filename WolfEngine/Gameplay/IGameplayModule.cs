using Microsoft.Extensions.DependencyInjection;
using WolfEngine.ECS;

namespace WolfEngine.Gameplay;

/// <summary>
/// The entry point of a game's gameplay assembly. The host binds it to each runtime world it loads: Play mode in the
/// editor, or the standalone runtime.
/// </summary>
public interface IGameplayModule
{
	/// <summary>
	/// Registers the gameplay assembly's own services, such as the player's inventory or a quest log, so systems can
	/// take them as constructor parameters. Called once per play session, before the first
	/// <see cref="CreateSystems"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The services live for the play session, not for one scene. They outlive scene loads, so state the player
	/// carries between scenes belongs in them rather than in systems or the module's fields. The host disposes the
	/// services it created when Play mode stops, when the editor reloads the gameplay assembly, and when the
	/// standalone game stops. Instances passed in, as with <c>AddSingleton(instance)</c>, are not disposed.
	/// </para>
	/// <para>
	/// Register singletons and transients. Gameplay has no scopes, so scoped registrations are refused, and so are
	/// open generic ones; register each closed type instead. Services can take engine services, such as
	/// <c>ILogService</c>, as constructor parameters, and a gameplay registration of an engine service type takes
	/// precedence over the engine's. Constructors are chosen by <see cref="ActivatorUtilities"/>.
	/// </para>
	/// <para>
	/// The engine does not know when the player starts a new game or loads a save; the game's own menu does. Reset or
	/// repopulate per-playthrough services from that code. The gameplay manual describes the pattern.
	/// </para>
	/// </remarks>
	/// <example>
	/// <code>
	/// public void ConfigureServices(IServiceCollection services)
	/// {
	/// 	services.AddSingleton&lt;Inventory&gt;();
	/// 	services.AddSingleton&lt;QuestLog&gt;();
	/// }
	///
	/// public IEnumerable&lt;ISystem&gt; CreateSystems(IServiceProvider serviceProvider)
	/// {
	/// 	// LootSystem(Inventory inventory, ILogService log) gets the gameplay and the engine service.
	/// 	yield return ActivatorUtilities.CreateInstance&lt;LootSystem&gt;(serviceProvider);
	/// }
	/// </code>
	/// </example>
	void ConfigureServices(IServiceCollection services)
	{
	}

	/// <summary>
	/// Creates the gameplay systems for a newly loaded world. Called on every scene load, after
	/// <see cref="OnUnloading"/> for the previous world and before <see cref="OnLoaded"/>.
	/// </summary>
	/// <param name="serviceProvider">
	/// Resolves the services registered in <see cref="ConfigureServices"/> first, then the engine's. Pass it to
	/// <see cref="ActivatorUtilities.CreateInstance{T}(IServiceProvider, object[])"/> to construct systems.
	/// </param>
	IEnumerable<ISystem> CreateSystems(IServiceProvider serviceProvider) => Array.Empty<ISystem>();

	void OnLoaded(World world);

	void OnUnloading(World world);

	void PhysicsUpdate(float fixedDeltaTime, World world);

	void Update(float deltaTime, World world);
}
