using Microsoft.Extensions.DependencyInjection;

namespace WolfEngine.ConsoleCommands;

/// <summary>Registers gameplay console commands from <see cref="Gameplay.IGameplayModule.ConfigureServices"/>.</summary>
public static class ConsoleCommandServiceCollectionExtensions
{
	/// <summary>
	/// Registers <typeparamref name="TCommand"/> as a console command of the gameplay module. It is constructed with its
	/// gameplay and engine services when the game starts, and is removed from the console when Play mode stops or the
	/// gameplay assembly is rebuilt.
	/// </summary>
	public static IServiceCollection AddConsoleCommand<TCommand>(this IServiceCollection services)
		where TCommand : ConsoleCommand
	{
		ArgumentNullException.ThrowIfNull(services);

		services.AddSingleton<ConsoleCommand, TCommand>();

		return services;
	}

	/// <summary>Registers a console command built by <paramref name="factory"/>, such as one from <see cref="ConsoleCommand.Create"/>.</summary>
	public static IServiceCollection AddConsoleCommand(
		this IServiceCollection services,
		Func<IServiceProvider, ConsoleCommand> factory)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(factory);

		services.AddSingleton(factory);

		return services;
	}
}
