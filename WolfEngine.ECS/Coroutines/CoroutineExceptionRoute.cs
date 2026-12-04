namespace WolfEngine.ECS;

/// <summary>
/// Where a <see cref="WorldManager"/> sends coroutine exceptions. Shared by every world it registers, so setting the
/// handler later reaches all of them.
/// </summary>
internal sealed class CoroutineExceptionRoute
{
	public Action<string, Exception>? Handler { get; set; }
}
