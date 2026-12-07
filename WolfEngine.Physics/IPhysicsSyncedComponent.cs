namespace WolfEngine.Physics;

/// <summary>
/// A component physics keeps a copy of, which it caches in the component's own internal fields when it applies it. Gameplay
/// edits components in place, so comparing the two is how a change is found.
/// </summary>
internal interface IPhysicsSyncedComponent
{
	/// <summary>Whether the component changed since physics last applied it.</summary>
	bool DiffersFromPhysics();
}
