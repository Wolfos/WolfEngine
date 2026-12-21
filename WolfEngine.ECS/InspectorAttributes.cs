namespace WolfEngine.ECS;

/// <summary>Draws a section heading above a component field or data-asset property in the editor.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class HeaderAttribute(string text) : Attribute
{
	public string Text { get; } = text;
}

/// <summary>Adds vertical space, in ImGui points, before an inspector member and its heading.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class SpaceAttribute : Attribute
{
	public float Height { get; }

	public SpaceAttribute(float height = 8.0f)
	{
		if (float.IsFinite(height) == false || height < 0.0f)
		{
			throw new ArgumentOutOfRangeException(nameof(height), "Inspector spacing must be finite and non-negative.");
		}

		Height = height;
	}
}

/// <summary>
/// Shows a unit, such as <c>m</c>, <c>s</c> or <c>dB</c>, dimmed after the value of a numeric field or data-asset
/// property in the editor. On a vector or a numeric array it applies to every component or element.
/// </summary>
/// <remarks>Presentation only: the value is stored, edited and read as it is, without conversion.</remarks>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class UnitAttribute : Attribute
{
	public string Suffix { get; }

	public UnitAttribute(string suffix)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(suffix);

		Suffix = suffix;
	}
}
