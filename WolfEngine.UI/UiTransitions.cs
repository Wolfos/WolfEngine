using System.Globalization;

namespace WolfEngine.UI;

internal enum UiEasing
{
	Linear,
	Ease,
	EaseIn,
	EaseOut,
	EaseInOut
}

/// <summary>How an element's opacity animates when its computed value changes, from <c>transition</c>.</summary>
internal readonly record struct UiOpacityTransition(float Duration, float Delay, UiEasing Easing)
{
	public static UiOpacityTransition None => default;
	public bool Active => Duration > 0;
}

/// <summary>Parses <c>transition</c> and evaluates CSS timing functions.</summary>
internal static class UiOpacityTransitions
{
	/// <summary>
	/// <c>none</c>, or a comma-separated list of <c>&lt;property&gt; &lt;duration&gt; [&lt;easing&gt;] [&lt;delay&gt;]</c>
	/// items. Only <c>opacity</c> and <c>all</c> animate, so a list naming another property is rejected rather than
	/// silently doing nothing.
	/// </summary>
	public static bool TryParse(string value, out UiOpacityTransition transition)
	{
		transition = UiOpacityTransition.None;

		if (value.Trim() == "none")
		{
			return true;
		}

		foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
		{
			var property = "all";
			var duration = -1.0f;
			var delay = 0.0f;
			var easing = UiEasing.Ease;

			foreach (var part in item.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
			{
				if (TryParseTime(part, out var seconds))
				{
					if (duration < 0)
					{
						duration = seconds;
					}
					else
					{
						delay = seconds;
					}

					continue;
				}

				if (TryParseEasing(part, out var parsedEasing))
				{
					easing = parsedEasing;
					continue;
				}

				property = part;
			}

			if (property is not ("opacity" or "all") || duration < 0)
			{
				transition = UiOpacityTransition.None;
				return false;
			}

			transition = new UiOpacityTransition(duration, delay, easing);
		}

		return true;
	}

	/// <summary>The eased progress at linear progress <paramref name="t"/>, from 0 to 1.</summary>
	public static float Ease(UiEasing easing, float t)
	{
		t = Math.Clamp(t, 0, 1);

		return easing switch
		{
			UiEasing.Ease => CubicBezier(0.25f, 0.1f, 0.25f, 1.0f, t),
			UiEasing.EaseIn => CubicBezier(0.42f, 0.0f, 1.0f, 1.0f, t),
			UiEasing.EaseOut => CubicBezier(0.0f, 0.0f, 0.58f, 1.0f, t),
			UiEasing.EaseInOut => CubicBezier(0.42f, 0.0f, 0.58f, 1.0f, t),
			_ => t
		};
	}

	private static bool TryParseTime(string value, out float seconds)
	{
		seconds = 0;
		var scale = 1.0f;
		ReadOnlySpan<char> number;

		if (value.EndsWith("ms", StringComparison.Ordinal))
		{
			number = value.AsSpan(0, value.Length - 2);
			scale = 0.001f;
		}
		else if (value.EndsWith('s'))
		{
			number = value.AsSpan(0, value.Length - 1);
		}
		else
		{
			return false;
		}

		if (float.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) == false ||
		    float.IsFinite(parsed) == false ||
		    parsed < 0)
		{
			return false;
		}

		seconds = parsed * scale;
		return true;
	}

	private static bool TryParseEasing(string value, out UiEasing easing)
	{
		easing = value switch
		{
			"linear" => UiEasing.Linear,
			"ease" => UiEasing.Ease,
			"ease-in" => UiEasing.EaseIn,
			"ease-out" => UiEasing.EaseOut,
			"ease-in-out" => UiEasing.EaseInOut,
			_ => (UiEasing)(-1)
		};

		return easing >= 0;
	}

	/// <summary>A CSS <c>cubic-bezier(x1, y1, x2, y2)</c> at input <paramref name="x"/>.</summary>
	private static float CubicBezier(float x1, float y1, float x2, float y2, float x)
	{
		// Solve x(t) = x for t with Newton's method, falling back to bisection, then return y(t).
		var t = x;
		for (var i = 0; i < 8; i++)
		{
			var error = Bezier(x1, x2, t) - x;
			if (MathF.Abs(error) < 1e-5f)
			{
				return Bezier(y1, y2, t);
			}

			var slope = BezierSlope(x1, x2, t);
			if (MathF.Abs(slope) < 1e-6f)
			{
				break;
			}

			t -= error / slope;
		}

		var low = 0.0f;
		var high = 1.0f;
		t = x;
		for (var i = 0; i < 32; i++)
		{
			var value = Bezier(x1, x2, t);
			if (MathF.Abs(value - x) < 1e-5f)
			{
				break;
			}

			if (value < x)
			{
				low = t;
			}
			else
			{
				high = t;
			}

			t = (low + high) * 0.5f;
		}

		return Bezier(y1, y2, t);
	}

	private static float Bezier(float p1, float p2, float t)
	{
		var inverse = 1 - t;
		return 3 * inverse * inverse * t * p1 + 3 * inverse * t * t * p2 + t * t * t;
	}

	private static float BezierSlope(float p1, float p2, float t)
	{
		var inverse = 1 - t;
		return 3 * inverse * inverse * p1 + 6 * inverse * t * (p2 - p1) + 3 * t * t * (1 - p2);
	}
}

/// <summary>
/// Runs opacity transitions on real time, so fades keep going while the game is paused or slowed. Keyed by element
/// identity: an element animates when its computed opacity changes, never when it first appears.
/// </summary>
internal sealed class UiOpacityAnimator
{
	private sealed class State
	{
		public float From;
		public float To;
		public float Current;
		public double Start;
		public UiOpacityTransition Transition;
		public int Generation;
	}

	private readonly Dictionary<long, State> _states = [];
	private readonly Stack<State> _pool = new();
	private readonly List<long> _stale = [];
	private int _generation;

	/// <summary>Whether any transition was still running at the last <see cref="Evaluate"/>.</summary>
	public bool Animating { get; private set; }

	public void BeginPass()
	{
		_generation++;
		Animating = false;
	}

	/// <summary>The opacity to draw <paramref name="node"/> with at <paramref name="now"/>, in real seconds.</summary>
	public float Evaluate(UiNode node, double now)
	{
		var target = node.Style.Opacity;
		var transition = node.Style.OpacityTransition;

		if (node.Identity == 0 || transition.Active == false)
		{
			return target;
		}

		if (_states.TryGetValue(node.Identity, out var state) == false)
		{
			state = _pool.Count > 0 ? _pool.Pop() : new State();
			state.From = target;
			state.To = target;
			state.Current = target;
			state.Start = now;
			state.Transition = transition;
			state.Generation = _generation;
			_states.Add(node.Identity, state);
			return target;
		}

		state.Generation = _generation;

		if (state.To.Equals(target) == false)
		{
			state.From = state.Current;
			state.To = target;
			state.Start = now;
			state.Transition = transition;
		}

		var elapsed = (float)(now - state.Start) - state.Transition.Delay;
		if (elapsed < 0)
		{
			state.Current = state.From;
			Animating = true;
			return state.Current;
		}

		var progress = state.Transition.Duration > 0
			? Math.Min(1.0f, elapsed / state.Transition.Duration)
			: 1.0f;
		state.Current = state.From + (state.To - state.From) * UiOpacityTransitions.Ease(state.Transition.Easing, progress);

		if (progress < 1.0f)
		{
			Animating = true;
		}

		return state.Current;
	}

	/// <summary>Forgets elements that were not evaluated since <see cref="BeginPass"/>: they left the tree.</summary>
	public void EndPass()
	{
		_stale.Clear();
		foreach (var pair in _states)
		{
			if (pair.Value.Generation != _generation)
			{
				_stale.Add(pair.Key);
			}
		}

		foreach (var identity in _stale)
		{
			_pool.Push(_states[identity]);
			_states.Remove(identity);
		}
	}
}
