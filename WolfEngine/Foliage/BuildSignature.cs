namespace WolfEngine;

/// <summary>
/// Receives the values a cached build depends on, in order. A cache writes them with one method for both
/// receivers below, so checking whether its build is current and recording what a new build depends on cannot drift
/// apart.
/// </summary>
internal interface IBuildSignatureSink
{
	/// <summary>An object compared by <see cref="object.Equals(object?, object?)"/>, which for assets is identity.</summary>
	void Add(object? value);

	/// <summary>A value compared without boxing it.</summary>
	void AddValue<T>(T? value) where T : struct, IEquatable<T>;
}

/// <summary>Records a signature, boxing its values. Only needed when a build is made.</summary>
internal struct BuildSignatureRecorder : IBuildSignatureSink
{
	private List<object?>? _values;

	public void Add(object? value)
	{
		(_values ??= new List<object?>()).Add(value);
	}

	public void AddValue<T>(T? value) where T : struct, IEquatable<T>
	{
		(_values ??= new List<object?>()).Add(value);
	}

	public readonly object?[] ToArray() => _values?.ToArray() ?? Array.Empty<object?>();
}

/// <summary>Compares a signature against a recorded one as it is written, allocating nothing.</summary>
internal struct BuildSignatureComparer : IBuildSignatureSink
{
	private readonly object?[] _recorded;
	private int _index;
	private bool _different;

	public BuildSignatureComparer(object?[] recorded)
	{
		_recorded = recorded;
	}

	public readonly bool Matches => _different == false && _index == _recorded.Length;

	public void Add(object? value)
	{
		if (_different || _index >= _recorded.Length || Equals(_recorded[_index], value) == false)
		{
			_different = true;
			return;
		}

		_index++;
	}

	public void AddValue<T>(T? value) where T : struct, IEquatable<T>
	{
		if (_different || _index >= _recorded.Length)
		{
			_different = true;
			return;
		}

		var recorded = _recorded[_index];
		var same = value is { } present
			? recorded is T recordedValue && present.Equals(recordedValue)
			: recorded is null;
		if (same == false)
		{
			_different = true;
			return;
		}

		_index++;
	}
}
