using System.Text.Json;
using Microsoft.Data.Sqlite;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Tests;

/// <summary>A read-only mount opens an asset index the editor's pipeline wrote.</summary>
[TestFixture]
public sealed class ReadOnlyAssetMountLoaderTests
{
	[Test]
	public void ReadOnlyLoaderOpensExistingIndexWithoutChangingIt()
	{
		var root = Path.Combine(Path.GetTempPath(), $"wolf-mount-{Guid.NewGuid():N}");
		try
		{
			Directory.CreateDirectory(root);
			new AssetPipelineIndex().Initialize(root);
			var databasePath = AssetPipelinePaths.GetSqlitePath(root);
			var timestamp = File.GetLastWriteTimeUtc(databasePath);
			File.WriteAllBytes(Path.Combine(root, ReadOnlyAssetMountLoader.ManifestFileName),
				JsonSerializer.SerializeToUtf8Bytes(new AssetMountManifest
				{
					Id = "engine",
					DisplayName = "Engine"
				}, AssetJson.SerializerOptions));

			var mount = ReadOnlyAssetMountLoader.Load(root);

			Assert.Multiple(() =>
			{
				Assert.That(mount.IsReadOnly, Is.True);
				Assert.That(mount.Database.Assets, Is.Empty);
				Assert.That(File.GetLastWriteTimeUtc(databasePath), Is.EqualTo(timestamp));
			});
		}
		finally
		{
			SqliteConnection.ClearAllPools();
			if (Directory.Exists(root)) Directory.Delete(root, true);
		}
	}
}
