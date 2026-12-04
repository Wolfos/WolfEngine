using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;

namespace WolfEngine.Tests;

/// <summary>
/// Culling bounds for skinned meshes are fitted to the pose being drawn, in the space it is drawn in, so a character whose
/// mesh is in other units than its rig is never culled while it is on screen.
/// </summary>
public sealed class SkinnedPoseBoundsTests
{
	[Test]
	public void PoseBounds_HoldACentimetreMeshDrawnByAMetreRig()
	{
		// A 1.8 m figure modelled in centimetres, whose rig scales it down by 100, as a model imported without unit
		// conversion has. Its bind-pose bounds sit about 90 m up.
		var mesh = CreateFigure();
		var palette = new[]
		{
			Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateTranslation(3.0f, 0.0f, -2.0f),
			Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateRotationX(0.6f) * Matrix4x4.CreateTranslation(3.0f, 0.1f, -2.0f)
		};
		var renderer = new SkinnedMeshRenderer
		{
			MeshBindToRig = Matrix4x4.Identity
		};
		renderer.PrepareSkinningPalette(palette, palette, 1, Matrix4x4.Identity);

		Assert.That(renderer.UpdatePoseBounds(mesh), Is.True);
		Assert.That(renderer.TryGetPoseBounds(out var bounds), Is.True);
		Assert.Multiple(() =>
		{
			Assert.That(mesh.BoundingSphere.Center.Y, Is.GreaterThan(50.0f), "the bind pose's bounds are in centimetres");
			Assert.That(bounds.Radius, Is.LessThan(2.0f), "the pose's bounds are in metres");
			foreach (var vertex in Skin(mesh, renderer.LocalSkinningMatrices))
			{
				Assert.That(Vector3.Distance(vertex, bounds.Center), Is.LessThanOrEqualTo(bounds.Radius + 1e-4f), $"{vertex}");
			}
		});
	}

	[Test]
	public void PoseBounds_AreRefittedOnlyWhenThePoseLeavesThem()
	{
		var mesh = CreateFigure();
		var renderer = new SkinnedMeshRenderer
		{
			MeshBindToRig = Matrix4x4.Identity
		};
		var scale = Matrix4x4.CreateScale(0.01f);
		var palette = new[]
		{
			scale,
			scale
		};
		renderer.PrepareSkinningPalette(palette, palette, 1, Matrix4x4.Identity);
		renderer.UpdatePoseBounds(mesh);
		renderer.TryGetPoseBounds(out var first);

		// A small step stays inside the headroom.
		palette = [scale, scale * Matrix4x4.CreateTranslation(0.0f, 0.02f, 0.0f)];
		renderer.PrepareSkinningPalette(palette, palette, 2, Matrix4x4.Identity);
		renderer.UpdatePoseBounds(mesh);
		renderer.TryGetPoseBounds(out var nudged);

		// A pose far from the last leaves it.
		palette = [scale * Matrix4x4.CreateTranslation(5.0f, 0.0f, 0.0f), scale * Matrix4x4.CreateTranslation(5.0f, 0.0f, 0.0f)];
		renderer.PrepareSkinningPalette(palette, palette, 3, Matrix4x4.Identity);
		renderer.UpdatePoseBounds(mesh);
		renderer.TryGetPoseBounds(out var moved);

		Assert.Multiple(() =>
		{
			Assert.That(nudged.Center, Is.EqualTo(first.Center));
			Assert.That(nudged.Radius, Is.EqualTo(first.Radius));
			Assert.That(moved.Center.X, Is.EqualTo(5.0f).Within(1e-3f));
			Assert.That(moved.Radius, Is.EqualTo(first.Radius).Within(1e-3f));
		});
	}

	[Test]
	public void PoseBounds_FollowTheMeshEntityRelativeToItsAnimator()
	{
		// The skin is drawn in the mesh entity's own space, so bounds are too, wherever the entity sits.
		var mesh = CreateFigure();
		var scale = Matrix4x4.CreateScale(0.01f);
		var palette = new[]
		{
			scale,
			scale
		};
		var meshToAnimator = Matrix4x4.CreateTranslation(0.0f, 0.0f, 4.0f);
		var renderer = new SkinnedMeshRenderer
		{
			MeshBindToRig = Matrix4x4.Identity
		};
		renderer.PrepareSkinningPalette(palette, palette, 1, meshToAnimator);

		renderer.UpdatePoseBounds(mesh);
		renderer.TryGetPoseBounds(out var bounds);

		Assert.That(bounds.Center.Z, Is.EqualTo(-4.0f).Within(1e-3f));
	}

	[Test]
	public void DrawDatabase_UsesTheLocalBoundsAMeshDrawIsGiven()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateFigure();
		var material = new Material("shader");
		var entity = new Entity(1, 1);
		var world = Matrix4x4.CreateScale(2.0f) * Matrix4x4.CreateTranslation(10.0f, 0.0f, 0.0f);
		var updates = new List<GpuDrawUpdate>();

		database.BeginSync();
		database.TouchMesh(entity, mesh, material, world, new BoundingSphere(new Vector3(0.0f, 1.0f, 0.0f), 1.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);
		var added = updates.Single(update => update.Type == GpuDrawUpdateType.Add).BoundsCenterRadius;

		updates.Clear();
		database.BeginSync();
		database.TouchMesh(entity, mesh, material, world, new BoundingSphere(new Vector3(0.0f, 1.0f, 0.0f), 1.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);
		var unchanged = updates.Count;

		updates.Clear();
		database.BeginSync();
		database.TouchMesh(entity, mesh, material, world, new BoundingSphere(new Vector3(0.0f, 0.0f, 3.0f), 0.5f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.Multiple(() =>
		{
			Assert.That(added, Is.EqualTo(new Vector4(10.0f, 2.0f, 0.0f, 2.0f)));
			Assert.That(unchanged, Is.Zero, "the same bounds upload nothing");
			Assert.That(
				updates.Single(update => update.Type == GpuDrawUpdateType.UpdateTransform).BoundsCenterRadius,
				Is.EqualTo(new Vector4(10.0f, 0.0f, 6.0f, 1.0f)));
		});
	}

	/// <summary>A strip 40 cm wide and 180 cm tall: its lower half moves with bone 0, its upper half with bone 1.</summary>
	private static Mesh CreateFigure()
	{
		Vector4[] vertices =
		[
			new(-20.0f, 0.0f, 0.0f, 1.0f),
			new(20.0f, 0.0f, 0.0f, 1.0f),
			new(20.0f, 90.0f, 0.0f, 1.0f),
			new(-20.0f, 90.0f, 0.0f, 1.0f),
			new(-20.0f, 180.0f, 0.0f, 1.0f),
			new(20.0f, 180.0f, 0.0f, 1.0f)
		];
		uint[] boneIndices =
		[
			0, 0, 0, 0,
			0, 0, 0, 0,
			0, 1, 0, 0,
			0, 1, 0, 0,
			1, 0, 0, 0,
			1, 0, 0, 0
		];
		float[] boneWeights =
		[
			1.0f, 0.0f, 0.0f, 0.0f,
			1.0f, 0.0f, 0.0f, 0.0f,
			0.5f, 0.5f, 0.0f, 0.0f,
			0.5f, 0.5f, 0.0f, 0.0f,
			1.0f, 0.0f, 0.0f, 0.0f,
			1.0f, 0.0f, 0.0f, 0.0f
		];

		return new Mesh(
			vertices,
			[0u, 2u, 1u, 0u, 3u, 2u, 3u, 5u, 2u, 3u, 4u, 5u],
			boneIndices: boneIndices,
			boneWeights: boneWeights);
	}

	/// <summary>Linear blend skinning, as the skinning pass does it.</summary>
	private static IEnumerable<Vector3> Skin(Mesh mesh, Matrix4x4[] palette)
	{
		for (var vertex = 0; vertex < mesh.VertexCount; vertex++)
		{
			var position = new Vector3(mesh.Vertices[vertex].X, mesh.Vertices[vertex].Y, mesh.Vertices[vertex].Z);
			var skinned = Vector3.Zero;
			for (var slot = 0; slot < Mesh.InfluencesPerVertex; slot++)
			{
				var influence = (vertex * Mesh.InfluencesPerVertex) + slot;
				skinned += mesh.BoneWeights![influence] * Vector3.Transform(position, palette[mesh.BoneIndices![influence]]);
			}

			yield return skinned;
		}
	}
}
