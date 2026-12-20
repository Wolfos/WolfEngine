using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering;

/// <summary>
/// Analyzes pass dependencies and generates resource barriers for the render graph.
/// </summary>
internal sealed class RenderGraphCompiler
{
	private readonly struct TransientLifetime
	{
		public TransientLifetime(int handleId, int firstUse, int lastUse, TextureDescriptor descriptor)
		{
			HandleId = handleId;
			FirstUse = firstUse;
			LastUse = lastUse;
			Descriptor = descriptor;
		}

		public int HandleId { get; }
		public int FirstUse { get; }
		public int LastUse { get; }
		public TextureDescriptor Descriptor { get; }
	}

	private struct AliasSlot
	{
		public AliasSlot(int slotId, int lastUse, TextureDescriptor descriptor)
		{
			SlotId = slotId;
			LastUse = lastUse;
			Descriptor = descriptor;
		}

		public int SlotId;
		public int LastUse;
		public TextureDescriptor Descriptor;
	}

	private readonly RenderGraphResourceRegistry _registry;
	private readonly Dictionary<int, ResourceState> _resourceStates = new();
	private readonly List<(int TrackingKey, ResourceState State)> _finalStates = new();
	// Scratch for alias assignment, kept between compiles: the graph is compiled every frame.
	private readonly Dictionary<int, (int FirstUse, int LastUse, TextureDescriptor Descriptor)> _lifetimesByHandle = new();
	private readonly List<TransientLifetime> _lifetimes = new();
	private readonly List<AliasSlot> _slots = new();
	private readonly Dictionary<int, int> _aliasAssignments = new();

	public RenderGraphCompiler(RenderGraphResourceRegistry registry)
	{
		_registry = registry ?? throw new ArgumentNullException(nameof(registry));
	}

	/// <summary>
	/// Compiles barriers for all passes based on resource usage patterns. The states the passes leave their
	/// resources in are held back until <see cref="CommitFinalStates"/>.
	/// </summary>
	/// <remarks>
	/// The registry's states describe what the GPU will see once every submitted command list has run. A frame
	/// can be compiled and then abandoned without submitting anything, so writing the final states here would
	/// leave persistent textures tracked in states they never reached, and the next frame's barriers would start
	/// from the wrong state.
	/// </remarks>
	public void Compile(IReadOnlyList<RenderGraphPass> passes)
	{
		_finalStates.Clear();
		if (passes == null || passes.Count == 0)
		{
			return;
		}

		var aliasAssignments = BuildTransientAliasAssignments(passes);
		_registry.AssignTransientTextureSlots(aliasAssignments);

		var resourceStates = _resourceStates;
		resourceStates.Clear();

		for (var passIndex = 0; passIndex < passes.Count; passIndex++)
		{
			var pass = passes[passIndex];

			for (var usageIndex = 0; usageIndex < pass.ResourceUsages.Count; usageIndex++)
			{
				var usage = pass.ResourceUsages[usageIndex];
				var resource = _registry.GetResource(usage.Handle);
				var trackingKey = _registry.GetStateTrackingKey(usage.Handle);
				var currentState = resourceStates.TryGetValue(trackingKey, out var state)
					? state
					: _registry.GetResourceStateByTrackingKey(usage.Handle, trackingKey);

				if (currentState != usage.State && (currentState & usage.State) != usage.State)
				{
					var barrier = new ResourceBarrierDescription(resource, currentState, usage.State);
					pass.AddBarrier(barrier);
				}

				resourceStates[trackingKey] = usage.State;
			}
		}

		foreach (var (trackingKey, finalState) in resourceStates)
		{
			_finalStates.Add((trackingKey, finalState));
		}

		resourceStates.Clear();
	}

	/// <summary>
	/// Records the states the last <see cref="Compile"/> leaves its resources in, once its passes are certain to
	/// be recorded and submitted. A frame that is abandoned instead does not call this, and its resources keep
	/// the states they had.
	/// </summary>
	public void CommitFinalStates()
	{
		foreach (var (trackingKey, finalState) in _finalStates)
		{
			_registry.SetResourceStateByTrackingKey(trackingKey, finalState);
		}

		_finalStates.Clear();
	}

	/// <summary>
	/// Validates that all resources used by passes are properly registered.
	/// </summary>
	public void Validate(IReadOnlyList<RenderGraphPass> passes)
	{
		foreach (var pass in passes)
		{
			foreach (var usage in pass.ResourceUsages)
			{
				try
				{
					_ = _registry.GetResource(usage.Handle);
				}
				catch (InvalidOperationException ex)
				{
					throw new InvalidOperationException(
						$"Pass '{pass.Name}' references unregistered resource handle {usage.Handle.Id}.", ex);
				}
			}
		}
	}

	/// <remarks>The dictionary is reused, so it holds this answer only until the next call.</remarks>
	private Dictionary<int, int> BuildTransientAliasAssignments(IReadOnlyList<RenderGraphPass> passes)
	{
		var lifetimesByHandle = _lifetimesByHandle;
		lifetimesByHandle.Clear();
		var assignments = _aliasAssignments;
		assignments.Clear();
		for (var passIndex = 0; passIndex < passes.Count; passIndex++)
		{
			var pass = passes[passIndex];
			for (var usageIndex = 0; usageIndex < pass.ResourceUsages.Count; usageIndex++)
			{
				var usage = pass.ResourceUsages[usageIndex];
				if (_registry.TryGetTransientTextureDescriptor(usage.Handle, out var descriptor) == false)
				{
					continue;
				}

				var handleId = usage.Handle.Id;
				if (lifetimesByHandle.TryGetValue(handleId, out var lifetime))
				{
					lifetime.LastUse = passIndex;
					lifetimesByHandle[handleId] = lifetime;
				}
				else
				{
					lifetimesByHandle[handleId] = (passIndex, passIndex, descriptor);
				}
			}
		}

		if (lifetimesByHandle.Count == 0)
		{
			return assignments;
		}

		var lifetimes = _lifetimes;
		lifetimes.Clear();
		foreach (var (handleId, lifetime) in lifetimesByHandle)
		{
			lifetimes.Add(new TransientLifetime(handleId, lifetime.FirstUse, lifetime.LastUse, lifetime.Descriptor));
		}

		lifetimes.Sort(static (a, b) =>
		{
			var firstCmp = a.FirstUse.CompareTo(b.FirstUse);
			return firstCmp != 0 ? firstCmp : a.LastUse.CompareTo(b.LastUse);
		});

		var slots = _slots;
		slots.Clear();
		var nextSlotId = 1;
		for (var i = 0; i < lifetimes.Count; i++)
		{
			var lifetime = lifetimes[i];
			var assignedSlot = 0;
			for (var slotIndex = 0; slotIndex < slots.Count; slotIndex++)
			{
				var slot = slots[slotIndex];
				if (slot.LastUse >= lifetime.FirstUse)
				{
					continue;
				}

				if (AreDescriptorsCompatible(slot.Descriptor, lifetime.Descriptor) == false)
				{
					continue;
				}

				slot.LastUse = lifetime.LastUse;
				slots[slotIndex] = slot;
				assignedSlot = slot.SlotId;
				break;
			}

			if (assignedSlot == 0)
			{
				assignedSlot = nextSlotId++;
				slots.Add(new AliasSlot(assignedSlot, lifetime.LastUse, lifetime.Descriptor));
			}

			assignments[lifetime.HandleId] = assignedSlot;
		}

		return assignments;
	}

	private static bool AreDescriptorsCompatible(TextureDescriptor a, TextureDescriptor b)
	{
		return a.Width == b.Width &&
		       a.Height == b.Height &&
		       a.Depth == b.Depth &&
		       a.Dimension == b.Dimension &&
		       a.Format == b.Format &&
		       a.Usage == b.Usage &&
		       a.MipLevels == b.MipLevels &&
		       a.IsSrgb == b.IsSrgb &&
		       a.ClearColor.Equals(b.ClearColor) &&
		       a.DepthClear.Equals(b.DepthClear);
	}
}
