using WolfEngine.ECS;
using WolfEngine.Rendering.Features;

namespace WolfEngine.Gameplay;

/// <summary>Owns one runtime world and the gameplay systems bound to it. Called only between host frames.</summary>
/// <param name="stopSceneAudio">
/// Stops the outgoing world's sounds when it is torn down, normally <c>IAudioRuntime.StopSceneAudio</c>, which leaves
/// music playing through the scene change.
/// </param>
public sealed class GameplayWorldSession(
	IWorldManager manager,
	IGameplayModule gameplay,
	IServiceProvider services,
	Action<World> bindView,
	Action stopSceneAudio)
{
	private readonly List<ISystem> _systems = [];
	public World? World { get; private set; }

	public void Replace(World next)
	{
		ArgumentNullException.ThrowIfNull(next);
		if (ReferenceEquals(next, World)) throw new ArgumentException("Replacement requires a new world.", nameof(next));
		// Verify the render binding before teardown. Loaders prepare the world before calling Replace.
		bindView(next);
		Stop();
		World = next;
		manager.RegisterWorld(next);
		(services.GetService(typeof(CoroutineService)) as CoroutineService)?.Bind(next);
		// Modules can keep system references in fields; unload must precede CreateSystems overwriting them.
		foreach (var system in gameplay.CreateSystems(services))
		{
			manager.AddSystem(system, SystemExecutionGroup.Gameplay);
			_systems.Add(system);
		}
		gameplay.OnLoaded(next);
	}

	public void Stop()
	{
		if (World is not { } old) return;
		World = null;
		var failures = new List<Exception>();
		void Clean(Action action)
		{
			try { action(); }
			catch (Exception exception) { failures.Add(exception); }
		}
		// Cancelled first, so coroutines' finally blocks run before OnUnloading and never against a world being torn down.
		Clean(old.Coroutines.CancelAll);
		Clean(() => (services.GetService(typeof(CoroutineService)) as CoroutineService)?.Bind(null));
		Clean(() => gameplay.OnUnloading(old));
		// Features the module forgot to unregister must not keep running against a world that is gone.
		Clean(() => (services.GetService(typeof(IRenderFeatureRegistry)) as IRenderFeatureRegistry)?.UnregisterWorld(old));
		Clean(stopSceneAudio);
		// Removal listeners must run before gameplay systems are detached.
		Clean(() => manager.RemoveWorld(old));
		foreach (var system in _systems) Clean(() => manager.RemoveSystem(system));
		_systems.Clear();
		if (failures.Count != 0) throw new AggregateException("World teardown failed.", failures);
	}
}
