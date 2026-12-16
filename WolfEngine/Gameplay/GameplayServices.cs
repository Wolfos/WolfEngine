using Microsoft.Extensions.DependencyInjection;
using WolfEngine.ConsoleCommands;

namespace WolfEngine.Gameplay;

/// <summary>
/// The services a gameplay module registered in <see cref="IGameplayModule.ConfigureServices"/>, for one play session.
/// <see cref="Provider"/> resolves them and falls back to the engine's services. Hosts create one when gameplay starts,
/// pass <see cref="Provider"/> to every <see cref="IGameplayModule.CreateSystems"/> of the session, and dispose it when
/// the session ends, after the gameplay systems are detached.
/// </summary>
internal sealed class GameplayServices : IDisposable
{
	private readonly ServiceProvider _moduleServices;
	private readonly List<IDisposable> _consoleCommandRegistrations = new();
	private bool _disposed;

	private GameplayServices(IGameplayModule module, ServiceProvider moduleServices, IServiceProvider provider)
	{
		Module = module;
		_moduleServices = moduleServices;
		Provider = provider;
	}

	/// <summary>The module whose services these are.</summary>
	public IGameplayModule Module { get; }

	/// <summary>Resolves the module's services first, then the engine's.</summary>
	public IServiceProvider Provider { get; }

	/// <summary>
	/// Calls <see cref="IGameplayModule.ConfigureServices"/> and builds the module's services on top of
	/// <paramref name="engineServices"/>. Nothing is constructed until it is first resolved.
	/// </summary>
	/// <exception cref="NotSupportedException">The module registered a scoped or open generic service.</exception>
	public static GameplayServices Create(IGameplayModule module, IServiceProvider engineServices)
	{
		ArgumentNullException.ThrowIfNull(module);
		ArgumentNullException.ThrowIfNull(engineServices);

		var registered = new ServiceCollection();
		module.ConfigureServices(registered);

		IServiceCollection moduleCollection = new ServiceCollection();
		foreach (var descriptor in registered)
		{
			moduleCollection.Add(ResolveThroughGameplayProvider(descriptor, engineServices));
		}

		var moduleServices = moduleCollection.BuildServiceProvider();
		var provider = new GameplayServiceProvider(moduleServices, engineServices);

		return new GameplayServices(module, moduleServices, provider);
	}

	/// <summary>
	/// Constructs the console commands the module registered with
	/// <see cref="ConsoleCommandServiceCollectionExtensions.AddConsoleCommand{TCommand}"/> and adds them to
	/// <paramref name="registry"/>. <see cref="Dispose"/> removes them again, so a reloaded gameplay assembly leaves none
	/// behind. A command whose name is taken is skipped; the others are still added.
	/// </summary>
	/// <returns>One message per command that could not be added, or for all of them if they could not be constructed.</returns>
	public IReadOnlyList<string> RegisterConsoleCommands(ConsoleCommandRegistry registry)
	{
		ArgumentNullException.ThrowIfNull(registry);
		ObjectDisposedException.ThrowIf(_disposed, this);

		if (_consoleCommandRegistrations.Count > 0)
		{
			throw new InvalidOperationException("The gameplay console commands are already registered.");
		}

		var errors = new List<string>();
		IEnumerable<ConsoleCommand> commands;
		try
		{
			commands = _moduleServices.GetServices<ConsoleCommand>().ToArray();
		}
		catch (Exception exception)
		{
			errors.Add($"Gameplay console commands could not be created: {exception.Message}");

			return errors;
		}

		foreach (var command in commands)
		{
			try
			{
				_consoleCommandRegistrations.Add(registry.Register(command));
			}
			catch (Exception exception)
			{
				errors.Add($"Gameplay console command {command.GetType().FullName} was not added: {exception.Message}");
			}
		}

		return errors;
	}

	/// <summary>
	/// Removes the module's console commands, then disposes the services the module's registrations created, newest
	/// first. Instances the module passed in are left alone. Safe to call more than once.
	/// </summary>
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		foreach (var registration in _consoleCommandRegistrations)
		{
			registration.Dispose();
		}

		_consoleCommandRegistrations.Clear();
		_moduleServices.Dispose();
	}

	/// <summary>
	/// The module's provider can't see engine services, so a registration it builds itself would fail on an engine
	/// constructor parameter. Each registration is turned into a factory that constructs through a provider which also
	/// sees the engine's services. The factories still run inside the module's provider, so it caches singletons and
	/// disposes what it created, and engine services, which it never creates, are never disposed by it.
	/// </summary>
	private static ServiceDescriptor ResolveThroughGameplayProvider(ServiceDescriptor descriptor, IServiceProvider engineServices)
	{
		if (descriptor.Lifetime == ServiceLifetime.Scoped)
		{
			throw new NotSupportedException(
				$"Gameplay service {descriptor.ServiceType} is scoped. Gameplay has no scopes; register it as a singleton or a transient.");
		}

		if (descriptor.ServiceType.IsGenericTypeDefinition)
		{
			throw new NotSupportedException(
				$"Gameplay service {descriptor.ServiceType} is an open generic registration. Register each closed type instead.");
		}

		if (descriptor.IsKeyedService)
		{
			return ResolveKeyedThroughGameplayProvider(descriptor, engineServices);
		}

		if (descriptor.ImplementationInstance is not null)
		{
			return descriptor;
		}

		if (descriptor.ImplementationFactory is { } factory)
		{
			return ServiceDescriptor.Describe(
				descriptor.ServiceType,
				services => factory(new GameplayServiceProvider(services, engineServices)),
				descriptor.Lifetime);
		}

		var implementationType = descriptor.ImplementationType
		                         ?? throw new InvalidOperationException($"Gameplay service {descriptor.ServiceType} has no implementation.");

		return ServiceDescriptor.Describe(
			descriptor.ServiceType,
			services => ActivatorUtilities.CreateInstance(new GameplayServiceProvider(services, engineServices), implementationType),
			descriptor.Lifetime);
	}

	private static ServiceDescriptor ResolveKeyedThroughGameplayProvider(ServiceDescriptor descriptor, IServiceProvider engineServices)
	{
		if (descriptor.KeyedImplementationInstance is not null)
		{
			return descriptor;
		}

		if (descriptor.KeyedImplementationFactory is { } factory)
		{
			return ServiceDescriptor.DescribeKeyed(
				descriptor.ServiceType,
				descriptor.ServiceKey,
				(services, key) => factory(new GameplayServiceProvider(services, engineServices), key),
				descriptor.Lifetime);
		}

		var implementationType = descriptor.KeyedImplementationType
		                         ?? throw new InvalidOperationException($"Gameplay service {descriptor.ServiceType} has no implementation.");

		return ServiceDescriptor.DescribeKeyed(
			descriptor.ServiceType,
			descriptor.ServiceKey,
			(services, _) => ActivatorUtilities.CreateInstance(new GameplayServiceProvider(services, engineServices), implementationType),
			descriptor.Lifetime);
	}
}
