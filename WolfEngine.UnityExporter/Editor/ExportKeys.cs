using System.Linq;
using UnityEditor;
using UnityEngine;

namespace WolfEngine.UnityExporter
{
	/// <summary>
	/// The keys the export uses to name Unity assets in its JSON and its file names. Every exporter goes through these, so
	/// a mesh, material or clip referenced from two places in an export carries the same key in both.
	/// </summary>
	public static class ExportKeys
	{
		/// <summary>A file-safe key unique to the asset: its name, its asset's GUID and its id within that asset.</summary>
		public static string ForAsset(Object asset, string name)
		{
			var safeName = MakeFileSafe(name);
			if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out var guid, out long localId))
			{
				return $"{safeName}_{guid.Substring(0, 8)}_{localId}";
			}

			return $"{safeName}_{asset.GetInstanceID()}";
		}

		/// <summary>The key of an animation clip, whether it is an asset of its own or a take inside a model file.</summary>
		public static string ForClip(AnimationClip clip)
		{
			return ForAsset(clip, clip.name);
		}

		/// <summary>Replaces every character other than letters, digits, '_' and '-' with '_'.</summary>
		public static string MakeFileSafe(string name)
		{
			return new string(name
				.Select(character => char.IsLetterOrDigit(character) || character == '_' || character == '-' ? character : '_')
				.ToArray());
		}
	}
}
