using Microsoft.Extensions.DependencyInjection;

namespace WolfEngine.Gameplay;

/// <summary>
/// Resolves from a gameplay module's services first and the engine's second, as if both were one collection with the
/// module's registered last. A list of services, <c>IEnumerable&lt;T&gt;</c>, holds the engine's followed by the
/// module's.
/// </summary>
internal sealed class GameplayServiceProvider : IKeyedServiceProvider, IServiceProviderIsKeyedService
{
	private readonly IServiceProvider _moduleServices;
	private readonly IServiceProvider _engineServices;

	public GameplayServiceProvider(IServiceProvider moduleServices, IServiceProvider engineServices)
	{
		_moduleServices = moduleServices ?? throw new ArgumentNullException(nameof(moduleServices));
		_engineServices = engineServices ?? throw new ArgumentNullException(nameof(engineServices));
	}

	public object? GetService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		// ActivatorUtilities asks these to decide which constructor parameters are services; both providers must answer.
		if (serviceType == typeof(IServiceProvider) ||
		    serviceType == typeof(IKeyedServiceProvider) ||
		    serviceType == typeof(IServiceProviderIsService) ||
		    serviceType == typeof(IServiceProviderIsKeyedService))
		{
			return this;
		}

		var moduleService = _moduleServices.GetService(serviceType);
		if (IsServiceList(serviceType))
		{
			return CombineLists(_engineServices.GetService(serviceType), moduleService);
		}

		return moduleService ?? _engineServices.GetService(serviceType);
	}

	public object? GetKeyedService(Type serviceType, object? serviceKey)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		var moduleService = (_moduleServices as IKeyedServiceProvider)?.GetKeyedService(serviceType, serviceKey);
		var engineService = moduleService is null || IsServiceList(serviceType)
			? (_engineServices as IKeyedServiceProvider)?.GetKeyedService(serviceType, serviceKey)
			: null;

		if (IsServiceList(serviceType))
		{
			return CombineLists(engineService, moduleService);
		}

		return moduleService ?? engineService;
	}

	public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
	{
		return GetKeyedService(serviceType, serviceKey)
		       ?? throw new InvalidOperationException($"No service for type '{serviceType}' with key '{serviceKey}' has been registered.");
	}

	public bool IsService(Type serviceType)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		if (serviceType == typeof(IServiceProvider) ||
		    serviceType == typeof(IKeyedServiceProvider) ||
		    serviceType == typeof(IServiceProviderIsService) ||
		    serviceType == typeof(IServiceProviderIsKeyedService))
		{
			return true;
		}

		return IsService(_moduleServices, serviceType) ||
		       IsService(_engineServices, serviceType);
	}

	public bool IsKeyedService(Type serviceType, object? serviceKey)
	{
		ArgumentNullException.ThrowIfNull(serviceType);

		return IsKeyedService(_moduleServices, serviceType, serviceKey) ||
		       IsKeyedService(_engineServices, serviceType, serviceKey);
	}

	private static bool IsService(IServiceProvider services, Type serviceType)
	{
		if (services.GetService(typeof(IServiceProviderIsService)) is IServiceProviderIsService query)
		{
			return query.IsService(serviceType);
		}

		return services.GetService(serviceType) is not null;
	}

	private static bool IsKeyedService(IServiceProvider services, Type serviceType, object? serviceKey)
	{
		if (services.GetService(typeof(IServiceProviderIsKeyedService)) is IServiceProviderIsKeyedService query)
		{
			return query.IsKeyedService(serviceType, serviceKey);
		}

		return false;
	}

	private static bool IsServiceList(Type serviceType)
	{
		return serviceType.IsConstructedGenericType &&
		       serviceType.GetGenericTypeDefinition() == typeof(IEnumerable<>);
	}

	private static object? CombineLists(object? engineList, object? moduleList)
	{
		if (engineList is not Array engineServices ||
		    engineServices.Length == 0)
		{
			return moduleList ?? engineList;
		}

		if (moduleList is not Array moduleServices ||
		    moduleServices.Length == 0)
		{
			return engineList;
		}

		var combined = Array.CreateInstanceFromArrayType(engineServices.GetType(), engineServices.Length + moduleServices.Length);
		Array.Copy(engineServices, combined, engineServices.Length);
		Array.Copy(moduleServices, 0, combined, engineServices.Length, moduleServices.Length);

		return combined;
	}
}
