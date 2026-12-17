using System.Numerics;
using System.Reflection;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.UI;
using WolfEngine.Gameplay;

namespace WolfEngine.Editor.Automation;

/// <summary>A scene entity target as a scene's target table lists it.</summary>
/// <param name="Position">World position, x, y and z.</param>
/// <param name="Rotation">World rotation as a quaternion, x, y, z and w.</param>
internal sealed record AutomationSceneEntityTargetResult(
	string ScenePath,
	Guid SceneId,
	Guid EntityId,
	Guid CellId,
	string Name,
	float[] Position,
	float[] Rotation);

/// <summary>A saved reference whose target can't be found.</summary>
internal sealed record AutomationMissingSceneEntityTargetResult(
	string SourcePath,
	string OwnerName,
	string Path,
	Guid SceneId,
	Guid TargetId,
	string Reason);

/// <param name="ReferenceCount">How many saved references the project holds.</param>
internal sealed record AutomationSceneEntityRefValidationResult(
	int ReferenceCount,
	IReadOnlyList<AutomationMissingSceneEntityTargetResult> Missing);

/// <summary>What following a scene entity reference in Play mode did.</summary>
/// <param name="ResolvedBeforeLoad">Whether the reference resolved in the scene that held it, before any load.</param>
/// <param name="SceneLoaded">Whether the target's scene had to be loaded.</param>
/// <param name="ResolvedAfterLoad">Whether the reference resolved in the Play-mode world after the load.</param>
/// <param name="TablePosition">The target's position in its scene's target table, known before loading.</param>
/// <param name="EntityPosition">The resolved entity's world position.</param>
/// <param name="ActiveScenePath">The Play-mode scene after following the reference.</param>
internal sealed record AutomationFollowSceneEntityRefResult(
	string OwnerName,
	string Field,
	Guid SceneId,
	Guid TargetId,
	string TargetName,
	Guid TargetCellId,
	bool ResolvedBeforeLoad,
	bool SceneLoaded,
	bool ResolvedAfterLoad,
	string ResolvedEntityName,
	float[] TablePosition,
	float[] EntityPosition,
	string ActiveScenePath,
	int TargetIndexCount,
	long EditorFrameSequence);

/// <summary>
/// Cross-scene entity references: list targets, set a reference, validate references, and follow one in Play mode
/// through the gameplay scene-load path, the way a door leads to a target in another scene.
/// </summary>
internal sealed partial class EditorRemoteAutomationController
{
	private EditorSceneEntityTargetDirectory? _sceneEntityTargets;

	private EditorSceneEntityTargetDirectory SceneEntityTargets =>
		_sceneEntityTargets ??= new EditorSceneEntityTargetDirectory(_projectService, () => _sceneWorkspace.CurrentScene);

	/// <summary>Replaces the authoring scene with a new, empty one, the way File > New Scene does.</summary>
	public Task<SceneSaveResult> NewSceneAsync(CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_commandService.RequestNewScene() == false)
			{
				throw new InvalidOperationException(
					"The editor did not start a new scene: stop Play mode and save or discard the open scene first.");
			}

			return new SceneSaveResult(
				_sceneWorkspace.CurrentScene.RelativeAssetPath,
				_sceneWorkspace.CurrentScene.AssetId,
				_editorFrameCoordinator.CompletedSequence);
		}, cancellationToken);

	/// <summary>The targets of one scene, or of every scene in the project when <paramref name="scenePath"/> is empty.</summary>
	public Task<IReadOnlyList<AutomationSceneEntityTargetResult>> ListSceneEntityTargetsAsync(
		string? scenePath,
		CancellationToken cancellationToken) =>
		Enqueue<IReadOnlyList<AutomationSceneEntityTargetResult>>(() =>
		{
			var directory = SceneEntityTargets;
			if (string.IsNullOrWhiteSpace(scenePath) == false)
			{
				var scene = ResolveSceneAsset(scenePath);
				return directory.GetTargets(new AssetRef<SceneAsset> { NodeId = scene.Id })
					.Select(target => ToResult(scene, target))
					.ToList();
			}

			return directory.GetAllTargets()
				.SelectMany(entry => entry.Targets.Select(target => ToResult(entry.Scene, target)))
				.ToList();
		}, cancellationToken);

	/// <summary>
	/// Sets a <see cref="SceneEntityRef"/> field of an authoring-scene component, as one undo step, the way the
	/// inspector's picker does.
	/// </summary>
	public Task<string> SetSceneEntityRefAsync(
		Guid entityId,
		string componentType,
		string field,
		string? scenePath,
		Guid? targetEntityId,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.IsActive)
			{
				throw new InvalidOperationException("Stop Play mode before editing the authoring scene.");
			}

			var scene = _sceneWorkspace.CurrentScene;
			var entity = GetActiveSceneEntity(scene, entityId);
			var type = FindEntityComponentType(scene.World, entity, componentType);
			var member = FindSceneEntityRefField(type, field);
			var reference = default(SceneEntityRef);
			if (string.IsNullOrWhiteSpace(scenePath) == false && targetEntityId is { } targetId)
			{
				reference = new SceneEntityRef(ResolveSceneAsset(scenePath).Id, targetId);
			}

			var edit = _sceneAuthoring.BeginComponentEdit(scene, [entity], type, $"Set {member.Name}");
			edit.Apply(target =>
			{
				var value = RuntimeComponentAccessor.ReadBoxed(scene.World, target, type);
				member.SetValue(value, reference);
				RuntimeComponentAccessor.WriteBoxed(scene.World, target, type, value);
			});
			edit.Commit();

			return reference.ToString();
		}, cancellationToken);

	/// <summary>Lists every saved reference in the project whose scene or target is missing.</summary>
	public Task<AutomationSceneEntityRefValidationResult> ValidateSceneEntityRefsAsync(CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var references = SceneEntityReferenceScanner.FindAll(_projectService);
			var missing = SceneEntityReferenceScanner.FindMissingTargets(_projectService, SceneEntityTargets)
				.Select(entry => new AutomationMissingSceneEntityTargetResult(
					entry.Reference.SourcePath,
					entry.Reference.OwnerName,
					entry.Reference.Path,
					entry.Reference.Reference.Scene.NodeId,
					entry.Reference.Reference.Target,
					entry.Reason))
				.ToList();

			return new AutomationSceneEntityRefValidationResult(references.Count, missing);
		}, cancellationToken);

	/// <summary>
	/// In Play mode, reads a <see cref="SceneEntityRef"/> from a component of <paramref name="entityId"/>, looks its
	/// target up in the target table, loads the target's scene through the gameplay scene-load service when it isn't
	/// the running one, and resolves the reference in the new world.
	/// </summary>
	public async Task<AutomationFollowSceneEntityRefResult> FollowSceneEntityRefAsync(
		Guid entityId,
		string? componentType,
		string? field,
		CancellationToken cancellationToken)
	{
		var request = await Enqueue(() =>
		{
			var runtime = _playSession.RuntimeScene
				?? throw new InvalidOperationException("Follow a reference in Play mode. Call enter_play_mode first.");
			var owner = GetActiveSceneEntity(runtime, entityId);
			var (memberName, reference) = ReadSceneEntityRef(runtime.World, owner, componentType, field);
			if (reference.IsSet == false)
			{
				throw new InvalidOperationException($"{memberName} on '{GetEntityName(runtime.World, owner)}' is not set.");
			}

			if (SceneEntityTargets.TryGetTarget(reference, out var target) == false)
			{
				throw new InvalidOperationException(
					$"{memberName} points at '{reference.Target:D}', which its scene's target table doesn't list.");
			}

			var resolvedBefore = reference.TryResolve(runtime.World, out _);
			Task? load = null;
			if (runtime.AssetId != reference.Scene.NodeId)
			{
				load = _sceneLoadRequests.LoadAsync(runtime.World, reference.Scene);
			}

			return (OwnerName: GetEntityName(runtime.World, owner), MemberName: memberName, Reference: reference, Target: target, ResolvedBefore: resolvedBefore, Load: load);
		}, cancellationToken).ConfigureAwait(false);

		if (request.Load is not null)
		{
			await request.Load.WaitAsync(cancellationToken).ConfigureAwait(false);
		}

		return await Enqueue(() =>
		{
			var runtime = _playSession.RuntimeScene
				?? throw new InvalidOperationException("Play mode stopped while the target's scene loaded.");
			var resolved = request.Reference.TryResolve(runtime.World, out var targetEntity);
			var position = Vector3.Zero;
			var name = string.Empty;
			if (resolved)
			{
				name = GetEntityName(runtime.World, targetEntity);
				if (runtime.World.TryGetCurrentWorldMatrix(targetEntity, out var matrix))
				{
					position = matrix.Translation;
				}
			}

			return new AutomationFollowSceneEntityRefResult(
				request.OwnerName,
				request.MemberName,
				request.Reference.Scene.NodeId,
				request.Reference.Target,
				request.Target.Name,
				request.Target.CellId,
				request.ResolvedBefore,
				request.Load is not null,
				resolved,
				name,
				ToArray(request.Target.Position),
				ToArray(position),
				runtime.RelativeAssetPath,
				runtime.World.SceneTargets.Count,
				_editorFrameCoordinator.CompletedSequence);
		}, cancellationToken).ConfigureAwait(false);
	}

	private AutomationSceneEntityTargetResult ToResult(AssetDatabaseEntry scene, SceneEntityTargetInfo target)
	{
		return new AutomationSceneEntityTargetResult(
			scene.RelativeAssetPath,
			scene.Id,
			target.EntityId,
			target.CellId,
			target.Name,
			ToArray(target.Position),
			[target.Rotation.X, target.Rotation.Y, target.Rotation.Z, target.Rotation.W]);
	}

	private static (string MemberName, SceneEntityRef Reference) ReadSceneEntityRef(
		World world,
		Entity entity,
		string? componentType,
		string? field)
	{
		var types = new List<Type>();
		world.GetComponentTypes(entity, types);
		foreach (var type in types)
		{
			if (string.IsNullOrWhiteSpace(componentType) == false && MatchesTypeName(type, componentType) == false)
			{
				continue;
			}

			foreach (var member in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
			{
				if (member.FieldType != typeof(SceneEntityRef))
				{
					continue;
				}

				if (string.IsNullOrWhiteSpace(field) == false &&
				    string.Equals(member.Name, field, StringComparison.Ordinal) == false)
				{
					continue;
				}

				var value = RuntimeComponentAccessor.ReadBoxed(world, entity, type);

				return ($"{type.Name}.{member.Name}", (SceneEntityRef)member.GetValue(value)!);
			}
		}

		throw new InvalidOperationException("The entity has no component with a matching SceneEntityRef field.");
	}

	private static Type FindEntityComponentType(World world, Entity entity, string componentType)
	{
		var types = new List<Type>();
		world.GetComponentTypes(entity, types);

		return types.FirstOrDefault(type => MatchesTypeName(type, componentType))
		       ?? throw new InvalidOperationException($"The entity has no '{componentType}' component.");
	}

	private static FieldInfo FindSceneEntityRefField(Type type, string field)
	{
		var member = type.GetField(field, BindingFlags.Public | BindingFlags.Instance);
		if (member is null || member.FieldType != typeof(SceneEntityRef))
		{
			throw new InvalidOperationException($"{type.Name} has no SceneEntityRef field '{field}'.");
		}

		return member;
	}

	private static bool MatchesTypeName(Type type, string name)
	{
		return string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase) ||
		       string.Equals(type.FullName, name, StringComparison.Ordinal);
	}
}
