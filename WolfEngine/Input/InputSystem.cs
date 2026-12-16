using System.Numerics;

namespace WolfEngine.Input;

/// <summary>
/// How gameplay reads input: register callbacks for <see cref="InputAction"/>s, and read the mouse position in the
/// gameplay viewport. Get it from the service provider. The engine feeds it from the platform every frame.
/// </summary>
public interface IInputSystem
{
	void RegisterButton(InputAction action, Action<InputActionCallback<bool>> callback);
	void RegisterAxis1D(InputAction action, Action<InputActionCallback<float>> callback);
	void RegisterAxis2D(InputAction action, Action<InputActionCallback<Vector2>> callback);

	/// <summary>Gets the mouse position normalized to the current pointer viewport.</summary>
	/// <remarks>Returns false until a position/context is known or while gameplay input is disabled or unfocused.</remarks>
	bool TryGetMouseViewportPosition(out Vector2 position)
	{
		position = default;
		return false;
	}
	/// <summary>Returns normalized mouse coordinates, or a non-finite vector when unavailable.</summary>
	Vector2 GetMouseViewportPosition() =>
		TryGetMouseViewportPosition(out var position) ? position : new Vector2(float.NaN);
}

/// <summary>
/// The host side of the input system. Platform hosts, the editor and editor automation feed device state, text and
/// pointer frames through it; gameplay reads the result through <see cref="IInputSystem"/>. Both resolve to the same
/// <see cref="InputSystem"/>.
/// </summary>
internal interface IInputFeed
{
	/// <summary>Sets a button binding, such as a key or a mouse button, down or up.</summary>
	void SetButton(InputActionBinding binding, bool isPressed);

	/// <summary>Sets a one-dimensional binding, such as a gamepad trigger.</summary>
	void SetAxis1D(InputActionBinding binding, float value);

	/// <summary>Sets a two-dimensional binding, such as the mouse position, mouse motion, the scroll wheel or a stick.</summary>
	void SetAxis2D(InputActionBinding binding, Vector2 value);

	/// <summary>
	/// Routes the pointer, key and text events queued since the last call through <paramref name="router"/>, such as
	/// the gameplay UI, and passes the ones it does not consume on to gameplay. Hosts call it once per update with the
	/// viewport the game is shown in.
	/// </summary>
	void ProcessPointerInput(IPointerInputRouter router, PointerInputContext context);

	/// <summary>
	/// Tells the input system whether the window has focus. Losing it releases the buttons and keys held at the time,
	/// and gameplay reads no mouse position until it returns.
	/// </summary>
	void SetPointerFocus(bool focused);

	/// <summary>
	/// Adds committed text, such as a typed character or the result of an IME composition, for gameplay UI text
	/// fields. Platform hosts call this alongside the key bindings.
	/// </summary>
	void AddTextInput(string text);

	/// <summary>Whether the window has focus, as last set with <see cref="SetPointerFocus"/>.</summary>
	bool PointerFocused { get; }
}

/// <summary>
/// The engine's input system: gameplay reads it as <see cref="IInputSystem"/>, and the host feeds it. Tests can
/// construct one and feed it input through <see cref="SetButton"/>, <see cref="SetAxis2D"/> and
/// <see cref="ProcessPointerInput"/>.
/// </summary>
public class InputSystem : IInputSystem, IInputFeed
{
	private readonly PointerInputQueue? _pointer;
	private readonly object _mouseViewportSync = new();
	private PointerInputContext _mouseViewportContext;
	private bool _hasMouseViewportContext;
	private Vector2 _localMousePosition;
	private bool _hasLocalMousePosition;
	private readonly Dictionary<InputActionBinding, bool> _pointerOwners = [];
	private readonly HashSet<InputActionBinding> _routedKeys = [];
	public InputSystem(PointerInputQueue? pointer = null) => _pointer = pointer;
	public void SetPointerFocus(bool focused) => _pointer?.SetFocus(focused);
	public bool PointerFocused => _pointer?.Focused ?? true;

	public void AddTextInput(string text) => _pointer?.EnqueueText(text);

	public void ProcessPointerInput(IPointerInputRouter router, PointerInputContext context)
	{
		context = context with { Focused = context.Focused && (_pointer?.Focused ?? true) };
		lock (_mouseViewportSync)
		{
			_mouseViewportContext = context;
			_hasMouseViewportContext = true;
		}
		router.BeginFrame(context);
		try
		{
			if (!context.Focused)
				foreach (var binding in _pointerOwners.Keys)
					if (!_pointerOwners[binding]) ApplyButton(binding, false);
			if (_pointer is null) return;
			var events = _pointer.Drain();
			try
			{
				foreach (var input in events)
				{
					if (input.Cancelled)
					{
						router.BeginFrame(context with { Focused = false });
						foreach (var owner in _pointerOwners) if (!owner.Value) ApplyButton(owner.Key, false);
						router.BeginFrame(context);
						continue;
					}
					var consumed = router.Route(input);
					if (input.IsText)
					{
						continue;
					}

					if (input.IsKey)
					{
						ApplyRoutedKey(input, consumed);
						continue;
					}

					if (PointerInputQueue.Button(input.Binding) >= 0)
					{
						if (input.Pressed) _pointerOwners[input.Binding] = consumed;
						else if (_pointerOwners.Remove(input.Binding, out var owner)) consumed = owner;
						if (!consumed) ApplyButton(input.Binding, input.Pressed);
					}
					else if (!consumed) ApplyAxis2D(input.Binding, input.Value);
				}
			}
			finally { events.Clear(); }
		}
		finally { router.EndFrame(); }
	}
	/// <summary>A key whose press the router consumed keeps its release away from gameplay too.</summary>
	private void ApplyRoutedKey(PointerInputEvent input, bool consumed)
	{
		if (input.Pressed)
		{
			if (consumed)
			{
				_routedKeys.Add(input.Binding);
				return;
			}

			ApplyButton(input.Binding, true);
			return;
		}

		if (_routedKeys.Remove(input.Binding))
		{
			return;
		}

		ApplyButton(input.Binding, false);
	}

	private const float AxisButtonThreshold = 0.5f;
	private const float Axis2DButtonThresholdSquared = AxisButtonThreshold * AxisButtonThreshold;

	private readonly Dictionary<InputActionBinding, bool> _buttonStates = new();
	private readonly Dictionary<InputActionBinding, float> _axis1DStates = new();
	private readonly Dictionary<InputActionBinding, Vector2> _axis2DStates = new();

	private readonly Dictionary<InputActionBinding, List<ButtonRegistration>> _bindingToButtonActions = new();
	private readonly Dictionary<InputActionBinding, List<Axis1DRegistration>> _bindingToAxis1DActions = new();
	private readonly Dictionary<InputActionBinding, List<Axis2DRegistration>> _bindingToAxis2DActions = new();

	public void RegisterButton(InputAction action, Action<InputActionCallback<bool>> callback)
	{
		if (callback == null)
		{
			throw new ArgumentNullException(nameof(callback));
		}

		ValidateAction(action, InputActionType.Button, null);

		var registration = new ButtonRegistration(action, callback);
		foreach (var binding in action.Bindings)
		{
			AddBindingMap(_bindingToButtonActions, binding, registration);
		}
	}

	public void RegisterAxis1D(InputAction action, Action<InputActionCallback<float>> callback)
	{
		if (callback == null)
		{
			throw new ArgumentNullException(nameof(callback));
		}

		ValidateAction(action, InputActionType.Axis1D, BindingKind.Axis1D);

		var registration = new Axis1DRegistration(action, callback);
		foreach (var binding in action.Bindings)
		{
			AddBindingMap(_bindingToAxis1DActions, binding, registration);
			if (_axis1DStates.ContainsKey(binding) == false)
			{
				_axis1DStates[binding] = 0.0f;
			}
		}
	}

	public void RegisterAxis2D(InputAction action, Action<InputActionCallback<Vector2>> callback)
	{
		if (callback == null)
		{
			throw new ArgumentNullException(nameof(callback));
		}

		ValidateAction(action, InputActionType.Axis2D, BindingKind.Axis2D);

		var registration = new Axis2DRegistration(action, callback);
		foreach (var binding in action.Bindings)
		{
			AddBindingMap(_bindingToAxis2DActions, binding, registration);
			if (_axis2DStates.ContainsKey(binding) == false)
			{
				_axis2DStates[binding] = Vector2.Zero;
			}
		}
	}

	public void SetButton(InputActionBinding binding, bool isPressed)
	{
		_pointer?.SetModifier(binding, isPressed);
		if (_pointer?.EnqueueButton(binding, isPressed) == true) return;
		if (_pointer?.EnqueueKey(binding, isPressed) == true) return;
		ApplyButton(binding, isPressed);
	}

	private void ApplyButton(InputActionBinding binding, bool isPressed)
	{
		EnsureBindingKind(binding, BindingKind.Button);

		var previous = _buttonStates.TryGetValue(binding, out var state) && state;
		if (previous == isPressed)
		{
			return;
		}

		_buttonStates[binding] = isPressed;

		if (_bindingToButtonActions.TryGetValue(binding, out var buttonActions))
		{
			foreach (var registration in buttonActions)
			{
				var newValue = EvaluateButton(registration.Action.Bindings);
				if (newValue == registration.CurrentValue)
				{
					continue;
				}

				var callback = new InputActionCallback<bool>(registration.Action, binding, newValue, registration.CurrentValue);
				registration.CurrentValue = newValue;
				registration.Callback(callback);
			}
		}
	}

	public void SetAxis1D(InputActionBinding binding, float value)
	{
		EnsureBindingKind(binding, BindingKind.Axis1D);

		var previous = _axis1DStates.TryGetValue(binding, out var state) ? state : 0.0f;
		if (FloatEquals(previous, value))
		{
			_axis1DStates[binding] = value;
			return;
		}

		_axis1DStates[binding] = value;

		if (_bindingToAxis1DActions.TryGetValue(binding, out var axisActions))
		{
			foreach (var registration in axisActions)
			{
				var newValue = EvaluateAxis1D(registration.Action.Bindings);
				if (FloatEquals(newValue, registration.CurrentValue))
				{
					continue;
				}

				var callback = new InputActionCallback<float>(registration.Action, binding, newValue, registration.CurrentValue);
				registration.CurrentValue = newValue;
				registration.Callback(callback);
			}
		}

		if (_bindingToButtonActions.TryGetValue(binding, out var buttonActions))
		{
			foreach (var registration in buttonActions)
			{
				var newValue = EvaluateButton(registration.Action.Bindings);
				if (newValue == registration.CurrentValue)
				{
					continue;
				}

				var callback = new InputActionCallback<bool>(registration.Action, binding, newValue, registration.CurrentValue);
				registration.CurrentValue = newValue;
				registration.Callback(callback);
			}
		}
	}

	public void SetAxis2D(InputActionBinding binding, Vector2 value)
	{
		if (binding == InputActionBinding.MousePosition && _pointer is null)
		{
			lock (_mouseViewportSync)
			{
				_localMousePosition = value;
				_hasLocalMousePosition = true;
			}
		}

		if (_pointer?.EnqueueAxis(binding, value) == true) return;
		ApplyAxis2D(binding, value);
	}

	public bool TryGetMouseViewportPosition(out Vector2 position)
	{
		position = default;
		Vector2 screenPosition;
		bool hasScreenPosition;
		if (_pointer is not null)
		{
			hasScreenPosition = _pointer.TryGetMousePosition(out screenPosition);
		}
		else
		{
			lock (_mouseViewportSync)
			{
				screenPosition = _localMousePosition;
				hasScreenPosition = _hasLocalMousePosition;
			}
		}

		if (hasScreenPosition == false)
		{
			return false;
		}

		PointerInputContext context;
		bool hasContext;
		lock (_mouseViewportSync)
		{
			context = _mouseViewportContext;
			hasContext = _hasMouseViewportContext;
		}

		if (hasContext == false || context.Enabled == false || context.Focused == false || (_pointer?.Focused ?? true) == false ||
		    IsFinite(screenPosition) == false || IsFinite(context.Origin) == false || IsFinite(context.Size) == false ||
		    context.Size.X <= 0.0f || context.Size.Y <= 0.0f)
		{
			return false;
		}

		position = (screenPosition - context.Origin) / context.Size;
		if (IsFinite(position) == false)
		{
			position = default;
			return false;
		}

		return true;
	}

	public Vector2 GetMouseViewportPosition() =>
		TryGetMouseViewportPosition(out var position) ? position : new Vector2(float.NaN);

	private static bool IsFinite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);

	private void ApplyAxis2D(InputActionBinding binding, Vector2 value)
	{
		EnsureBindingKind(binding, BindingKind.Axis2D);

		var previous = _axis2DStates.TryGetValue(binding, out var state) ? state : Vector2.Zero;
		// Scroll and mouse motion are relative: two equal steps in a row are two movements, not an unchanged state.
		var isRelative = binding is InputActionBinding.MouseScroll or InputActionBinding.MouseDelta;
		if (isRelative == false && Vector2Equals(previous, value))
		{
			_axis2DStates[binding] = value;
			return;
		}

		_axis2DStates[binding] = value;

		if (_bindingToAxis2DActions.TryGetValue(binding, out var axisActions))
		{
			foreach (var registration in axisActions)
			{
				var newValue = EvaluateAxis2D(registration.Action.Bindings);
				if (isRelative == false && Vector2Equals(newValue, registration.CurrentValue))
				{
					continue;
				}

				var callback = new InputActionCallback<Vector2>(registration.Action, binding, newValue, registration.CurrentValue);
				registration.CurrentValue = newValue;
				registration.Callback(callback);
			}
		}

		if (_bindingToButtonActions.TryGetValue(binding, out var buttonActions))
		{
			foreach (var registration in buttonActions)
			{
				var newValue = EvaluateButton(registration.Action.Bindings);
				if (newValue == registration.CurrentValue)
				{
					continue;
				}

				var callback = new InputActionCallback<bool>(registration.Action, binding, newValue, registration.CurrentValue);
				registration.CurrentValue = newValue;
				registration.Callback(callback);
			}
		}
	}

	private bool EvaluateButton(InputActionBinding[] bindings)
	{
		foreach (var binding in bindings)
		{
			switch (GetBindingKind(binding))
			{
				case BindingKind.Button when _buttonStates.TryGetValue(binding, out var isPressed) && isPressed:
					return true;
				case BindingKind.Axis1D when _axis1DStates.TryGetValue(binding, out var axis1D):
					if (Math.Abs(axis1D) >= AxisButtonThreshold)
					{
						return true;
					}
					break;
				case BindingKind.Axis2D when _axis2DStates.TryGetValue(binding, out var axis2D):
					if (axis2D.LengthSquared() >= Axis2DButtonThresholdSquared)
					{
						return true;
					}
					break;
			}
		}

		return false;
	}

	private float EvaluateAxis1D(InputActionBinding[] bindings)
	{
		var bestValue = 0.0f;
		var bestMagnitude = 0.0f;

		foreach (var binding in bindings)
		{
			if (_axis1DStates.TryGetValue(binding, out var value) == false)
			{
				continue;
			}

			var magnitude = Math.Abs(value);
			if (magnitude > bestMagnitude)
			{
				bestMagnitude = magnitude;
				bestValue = value;
			}
		}

		return bestValue;
	}

	private Vector2 EvaluateAxis2D(InputActionBinding[] bindings)
	{
		var bestValue = Vector2.Zero;
		var bestLengthSquared = 0.0f;

		foreach (var binding in bindings)
		{
			if (_axis2DStates.TryGetValue(binding, out var value) == false)
			{
				continue;
			}

			var lengthSquared = value.LengthSquared();
			if (lengthSquared > bestLengthSquared)
			{
				bestLengthSquared = lengthSquared;
				bestValue = value;
			}
		}

		return bestValue;
	}

	private static void AddBindingMap<TRegistration>(Dictionary<InputActionBinding, List<TRegistration>> map, InputActionBinding binding, TRegistration registration)
	{
		if (map.TryGetValue(binding, out var registrations))
		{
			registrations.Add(registration);
			return;
		}

		map[binding] = new List<TRegistration> { registration };
	}

	private static void ValidateAction(InputAction action, InputActionType expectedType, BindingKind? expectedBindingKind)
	{
		if (action.Type != expectedType)
		{
			throw new ArgumentException($"InputAction '{action.Name}' must be registered as {expectedType}.", nameof(action));
		}

		if (action.Bindings == null || action.Bindings.Length == 0)
		{
			throw new ArgumentException($"InputAction '{action.Name}' must declare at least one binding.", nameof(action));
		}

		foreach (var binding in action.Bindings)
		{
			if (binding == InputActionBinding.None)
			{
				throw new ArgumentException($"InputAction '{action.Name}' cannot use the 'None' binding.", nameof(action));
			}

			if (expectedBindingKind.HasValue == false)
			{
				continue;
			}

			var kind = GetBindingKind(binding);
			if (kind != expectedBindingKind.Value)
			{
				throw new ArgumentException($"InputAction '{action.Name}' expects {expectedBindingKind.Value} bindings but found {binding} ({kind}).", nameof(action));
			}
		}
	}

	private static void EnsureBindingKind(InputActionBinding binding, BindingKind expected)
	{
		var kind = GetBindingKind(binding);
		if (kind != expected)
		{
			throw new ArgumentException($"Binding {binding} has kind {kind} but expected {expected}.", nameof(binding));
		}
	}

	private static BindingKind GetBindingKind(InputActionBinding binding) => binding switch
	{
		InputActionBinding.MousePosition => BindingKind.Axis2D,
		InputActionBinding.MouseDelta => BindingKind.Axis2D,
		InputActionBinding.MouseScroll => BindingKind.Axis2D,
		InputActionBinding.GamepadLeftStick => BindingKind.Axis2D,
		InputActionBinding.GamepadRightStick => BindingKind.Axis2D,
		InputActionBinding.GamepadDpad => BindingKind.Axis2D,
		InputActionBinding.GamepadLeftTrigger => BindingKind.Axis1D,
		InputActionBinding.GamepadRightTrigger => BindingKind.Axis1D,
		_ => BindingKind.Button
	};

	private static bool FloatEquals(float a, float b) => Math.Abs(a - b) <= 0.0001f;

	private static bool Vector2Equals(Vector2 a, Vector2 b) => Vector2.DistanceSquared(a, b) <= 0.0001f;

	private sealed class ButtonRegistration
	{
		public ButtonRegistration(InputAction action, Action<InputActionCallback<bool>> callback)
		{
			Action = action;
			Callback = callback;
		}

		public InputAction Action { get; }
		public Action<InputActionCallback<bool>> Callback { get; }
		public bool CurrentValue { get; set; }
	}

	private sealed class Axis1DRegistration
	{
		public Axis1DRegistration(InputAction action, Action<InputActionCallback<float>> callback)
		{
			Action = action;
			Callback = callback;
		}

		public InputAction Action { get; }
		public Action<InputActionCallback<float>> Callback { get; }
		public float CurrentValue { get; set; }
	}

	private sealed class Axis2DRegistration
	{
		public Axis2DRegistration(InputAction action, Action<InputActionCallback<Vector2>> callback)
		{
			Action = action;
			Callback = callback;
		}

		public InputAction Action { get; }
		public Action<InputActionCallback<Vector2>> Callback { get; }
		public Vector2 CurrentValue { get; set; }
	}

	private enum BindingKind
	{
		Button,
		Axis1D,
		Axis2D
	}
}
