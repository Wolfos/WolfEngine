using WolfEngine.Animation;

namespace WolfEngine.Editor.UI;

/// <summary>Shared selection and editing for the timeline and the clip inspector.</summary>
internal sealed class AnimationClipMetadataEditor(AnimationClipEditorSession session)
{
	private AnimationCurve? _curve;
	private AnimationMarker? _marker;
	private int _key = -1;

	// Undo, redo and external metadata replacement can replace the entire list.
	public AnimationCurve? Curve => _curve is not null && session.MetadataDocument?.Clip.Curves.Contains(_curve) == true ? _curve : null;
	public AnimationMarker? Marker => _marker is not null && session.MetadataDocument?.Clip.Markers.Contains(_marker) == true ? _marker : null;
	public int Key => Curve is { } curve && _key < curve.Times.Length ? _key : -1;
	public bool HasSelection => Marker is not null || Curve is not null;

	public void ClearSelection()
	{
		_marker = null;
		_curve = null;
		_key = -1;
	}

	public void Select(AnimationCurve curve, int key = -1)
	{
		session.ClearKeySelection();
		_marker = null;
		_curve = curve;
		_key = key;
		if (key >= 0) Seek(curve.Times[key]);
	}

	public void Select(AnimationMarker marker)
	{
		session.ClearKeySelection();
		_curve = null;
		_key = -1;
		_marker = marker;
		Seek(marker.Time);
	}

	private void Seek(float seconds) => session.SetPlayhead((int)MathF.Round(seconds * session.FramesPerSecond));

	public float Time(float frame) => Math.Clamp(frame / session.FramesPerSecond, 0, session.DurationSeconds);

	public void AddMarker(float time)
	{
		if (!session.CanEditMetadata) return;
		var document = session.MetadataDocument!;
		using var edit = document.BeginMetadataEdit("Add Marker");
		var marker = new AnimationMarker { Name = "Marker", Time = Math.Clamp(time, 0, session.DurationSeconds) };
		document.Clip.Markers.Add(marker);
		Select(marker);
	}

	public void AddCurve()
	{
		if (!session.CanEditMetadata) return;
		var document = session.MetadataDocument!;
		using var edit = document.BeginMetadataEdit("Add Curve");
		var curves = document.Clip.Curves;
		var suffix = curves.Count;
		while (curves.Any(curve => curve.Name == "Curve" + suffix)) suffix++;
		var curve = new AnimationCurve { Name = "Curve" + suffix };
		curves.Add(curve);
		Select(curve);
	}

	public void AddKey(AnimationCurve curve, float time, float? value = null)
	{
		if (!session.CanEditMetadata) return;
		time = Math.Clamp(time, 0, session.DurationSeconds);
		var index = Array.BinarySearch(curve.Times, time);
		if (index >= 0)
		{
			Select(curve, index);
			return;
		}

		var cursor = 0;
		var sample = value ?? curve.Compile().Evaluate(time, ref cursor);
		if (!float.IsFinite(sample)) return;
		using var edit = session.MetadataDocument!.BeginMetadataEdit("Add Curve Key");
		index = ~index;
		curve.Times = Insert(curve.Times, time);
		curve.Values = Insert(curve.Values, sample);
		if (curve.InTangents is { } input) curve.InTangents = Insert(input, 0);
		if (curve.OutTangents is { } output) curve.OutTangents = Insert(output, 0);
		Select(curve, index);

		float[] Insert(float[] values, float item) => [.. values.AsSpan(0, index), item, .. values.AsSpan(index)];
	}

	public void MoveSelected(float time, float? value = null)
	{
		if (!session.CanEditMetadata || !float.IsFinite(time)) return;
		time = Math.Clamp(time, 0, session.DurationSeconds);
		if (Marker is { } marker)
		{
			using var edit = session.MetadataDocument!.BeginMetadataEdit("Move Marker");
			marker.Time = time;
			Seek(time);
		}
		else if (Curve is { } curve && Key >= 0)
		{
			using var edit = session.MetadataDocument!.BeginMetadataEdit("Move Curve Key");
			if (value is { } y && float.IsFinite(y)) curve.Values[_key] = y;

			// A time collision must never overwrite a neighbouring key. Carry both tangents
			// with the selected point when crossing other keys.
			var target = Array.BinarySearch(curve.Times, time);
			if (target < 0)
			{
				target = ~target;
				if (target > _key) target--;
				Move(curve.Times);
				Move(curve.Values);
				Move(curve.InTangents);
				Move(curve.OutTangents);
				_key = target;
				curve.Times[_key] = time;
			}

			Seek(curve.Times[_key]);

			void Move(float[]? array)
			{
				if (array is null || target == _key) return;
				var item = array[_key];
				if (target < _key) Array.Copy(array, target, array, target + 1, _key - target);
				else Array.Copy(array, _key + 1, array, _key, target - _key);
				array[target] = item;
			}
		}
	}

	public bool DeleteSelection()
	{
		if (!session.CanEditMetadata || session.IsEditing) return false;
		var document = session.MetadataDocument!;
		if (Marker is { } marker)
		{
			using var edit = document.BeginMetadataEdit("Remove Marker");
			document.Clip.Markers.Remove(marker);
			ClearSelection();
			return true;
		}

		if (Curve is not { } curve || Key < 0) return false;
		using var change = document.BeginMetadataEdit("Remove Curve Key");
		curve.Times = Remove(curve.Times);
		curve.Values = Remove(curve.Values);
		if (curve.InTangents is { } input) curve.InTangents = Remove(input);
		if (curve.OutTangents is { } output) curve.OutTangents = Remove(output);
		_key = -1;
		return true;

		float[] Remove(float[] values) => [.. values.AsSpan(0, _key), .. values.AsSpan(_key + 1)];
	}
}
