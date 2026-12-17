using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Input;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class EditorCameraSystemTests
{
	[Test]
	public void InputAndPoseChangesAreScopedToTheChosenView()
	{
		var input = new InputSystem();
		var states = new EditorViewportStateBus();
		var system = new EditorCameraSystem(input, states);
		var primaryWorld = new World(WorldTag.Editor);
		var previewWorld = new World(WorldTag.Editor);
		var primary = CreateCamera(primaryWorld, RenderViewId.Primary);
		var previewView = RenderViewId.FromIndex(1);
		var preview = CreateCamera(previewWorld, previewView);

		states.PublishUiState(RenderViewId.Primary, VisibleState(rightStartedHere: false));
		states.PublishUiState(previewView, VisibleState(rightStartedHere: true));
		input.SetButton(InputActionBinding.MouseButtonRight, true);
		input.SetButton(InputActionBinding.KeyW, true);
		input.SetAxis2D(InputActionBinding.MouseDelta, new Vector2(20.0f, 0.0f));
		system.BeginFrame(1.0f);
		system.Update(1.0f, primaryWorld); // Primary is deliberately visited first.
		system.Update(1.0f, previewWorld);

		Assert.That(primaryWorld.GetComponent<LocalTransform>(primary).LocalPosition, Is.EqualTo(Vector3.Zero));
		Assert.That(previewWorld.GetComponent<LocalTransform>(preview).LocalPosition.Length(), Is.GreaterThan(4.9f));
		Assert.That(primaryWorld.GetComponent<EditorCameraMover>(primary).Yaw, Is.EqualTo(0.0f));
		Assert.That(previewWorld.GetComponent<EditorCameraMover>(preview).Yaw, Is.GreaterThan(0.0f));
		var previewAfterInput = previewWorld.GetComponent<LocalTransform>(preview).LocalPosition;

		input.SetButton(InputActionBinding.MouseButtonRight, false);
		states.PublishUiState(previewView, VisibleState(rightStartedHere: false));
		states.PublishUiState(RenderViewId.Primary, VisibleState(rightStartedHere: true));
		input.SetButton(InputActionBinding.MouseButtonRight, true);
		input.SetAxis2D(InputActionBinding.MouseDelta, new Vector2(-20.0f, 0.0f));
		system.BeginFrame(1.0f);
		system.Update(1.0f, previewWorld); // Reverse visitation order for the second drag.
		system.Update(1.0f, primaryWorld);
		Assert.That(previewWorld.GetComponent<LocalTransform>(preview).LocalPosition, Is.EqualTo(previewAfterInput));
		Assert.That(primaryWorld.GetComponent<LocalTransform>(primary).LocalPosition.Length(), Is.GreaterThan(4.9f));
		Assert.That(primaryWorld.GetComponent<EditorCameraMover>(primary).Yaw, Is.LessThan(0.0f));
		input.SetButton(InputActionBinding.MouseButtonRight, false);
		system.BeginFrame(1.0f);

		Assert.That(system.TryGetCameraPose(previewView, out var previewPosition, out _), Is.True);
		Assert.That(previewPosition, Is.EqualTo(previewAfterInput));

		states.PublishUiState(previewView, SceneViewportUiState.Hidden);
		system.BeginFrame(1.0f);
		var before = previewWorld.GetComponent<LocalTransform>(preview).LocalPosition;
		system.Update(1.0f, previewWorld);
		Assert.That(previewWorld.GetComponent<LocalTransform>(preview).LocalPosition, Is.EqualTo(before));
	}

	[Test]
	public void SetCameraPose_LooksAtTargetAndSurvivesTheNextUpdate()
	{
		var states = new EditorViewportStateBus();
		var system = new EditorCameraSystem(new InputSystem(), states);
		var world = new World(WorldTag.Editor);
		var camera = CreateCamera(world, RenderViewId.Primary);
		system.Update(0, world);
		var position = new Vector3(30, 50, -40);
		var target = new Vector3(0, 5, 0);
		Assert.That(system.TrySetCameraPose(RenderViewId.Primary, position, target), Is.True);
		system.Update(0, world);
		Assert.That(system.TryGetCameraPose(out var actualPosition, out var actualForward), Is.True);
		Assert.That(actualPosition, Is.EqualTo(position));
		Assert.That(Vector3.Distance(actualForward, Vector3.Normalize(target - position)), Is.LessThan(0.0001f));
		Assert.That(world.GetComponent<LocalTransform>(camera).LocalPosition, Is.EqualTo(position));
	}

	[Test]
	public void SpeedBoost_AcceleratesWhileHeldAndResetsOnRelease()
	{
		var input = new InputSystem();
		var states = new EditorViewportStateBus();
		var system = new EditorCameraSystem(input, states);
		var world = new World(WorldTag.Editor);
		var camera = CreateCamera(world, RenderViewId.Primary);

		states.PublishUiState(RenderViewId.Primary, VisibleState(rightStartedHere: true));
		input.SetButton(InputActionBinding.MouseButtonRight, true);
		input.SetButton(InputActionBinding.KeyW, true);
		input.SetButton(InputActionBinding.KeyLeftShift, true);

		var start = EditorCameraSystem.BoostStartMultiplier;
		var max = EditorCameraSystem.BoostMaxMultiplier;
		var rampLength = EditorCameraSystem.BoostRampEndSeconds - EditorCameraSystem.BoostRampStartSeconds;

		// Held 0.5 s, then 1 s: still before the ramp starts.
		Assert.That(MoveOneFrame(system, world, camera, 0.5f), Is.EqualTo(start).Within(0.0001f));
		Assert.That(MoveOneFrame(system, world, camera, 0.5f), Is.EqualTo(start).Within(0.0001f));

		// Halfway up the ramp, then at its end, then past it.
		Assert.That(MoveOneFrame(system, world, camera, rampLength * 0.5f), Is.EqualTo((start + max) * 0.5f).Within(0.0001f));
		Assert.That(MoveOneFrame(system, world, camera, rampLength * 0.5f), Is.EqualTo(max).Within(0.0001f));
		Assert.That(MoveOneFrame(system, world, camera, 5.0f), Is.EqualTo(max).Within(0.0001f));

		input.SetButton(InputActionBinding.KeyLeftShift, false);
		Assert.That(MoveOneFrame(system, world, camera, 1.0f), Is.EqualTo(1.0f).Within(0.0001f));

		input.SetButton(InputActionBinding.KeyLeftShift, true);
		Assert.That(MoveOneFrame(system, world, camera, 0.5f), Is.EqualTo(start).Within(0.0001f));
	}

	/// <summary>Runs one frame and returns the camera's speed as a multiple of its base move speed.</summary>
	private static float MoveOneFrame(EditorCameraSystem system, World world, Entity camera, float deltaTime)
	{
		var before = world.GetComponent<LocalTransform>(camera).LocalPosition;

		system.BeginFrame(deltaTime);
		system.Update(deltaTime, world);

		var after = world.GetComponent<LocalTransform>(camera).LocalPosition;
		var moveSpeed = world.GetComponent<EditorCameraMover>(camera).MoveSpeed;

		return Vector3.Distance(before, after) / (moveSpeed * deltaTime);
	}

	private static Entity CreateCamera(World world, RenderViewId view)
	{
		var entity = world.CreateEntity($"Camera {view}", Matrix4x4.Identity);
		world.AddComponent(entity, new EditorCameraMover { View = view });
		return entity;
	}

	private static SceneViewportUiState VisibleState(bool rightStartedHere) => new(
		visible: true,
		contentSizePixels: new Int2(640, 480),
		resolutionScale: 1.0f,
		requestedDebugViewId: SceneDebugViewIds.FinalColor,
		hovered: true,
		focused: true,
		pointerAvailable: true,
		pointerCaptured: rightStartedHere,
		rightMousePressStartedHere: rightStartedHere,
		imageMin: Vector2.Zero,
		imageMax: new Vector2(640, 480));
}
