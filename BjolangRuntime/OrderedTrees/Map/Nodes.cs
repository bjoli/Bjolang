using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Bjolang.Runtime.OrderedTrees.MapNodes;

[Flags]
public enum NodeFlags : byte
{
    None = 0,
    IsLeaf = 1 << 0,
    IsRoot = 1 << 1
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[NonUserCode]
public struct NodeHeader
{
    // 6 Bytes: OwnerId for Copy-on-Write (CoW)
    public OwnerId Owner;

    // 1 Byte: Number of items currently used
    public byte Count;

    // 1 Byte: Type flags (Leaf, Root, etc.)
    public NodeFlags Flags;

    public NodeHeader(OwnerId owner, byte count, NodeFlags flags)
    {
        Owner = owner;
        Count = count;
        Flags = flags;
    }
}

[InlineArray(32)]
[NonUserCode]
public struct KeyBuffer<TK>
{
    private TK _element0;
}

// Constraint: Internal Nodes fixed at 32 children.
// This removes the need for a separate array allocation for children references.
[InlineArray(32)]
[NonUserCode]
public struct NodeBuffer<TV>
{
    private Node<TV>? _element0;
}

[NonUserCode]
public abstract class Node<TK>
{
    public NodeHeader Header;

    protected Node(OwnerId owner, NodeFlags flags)
    {
        Header = new NodeHeader(owner, 0, flags);
    }

    public abstract Span<TK> GetKeys(); 
    
    public bool IsLeaf => (Header.Flags & NodeFlags.IsLeaf) != 0;

    public abstract Node<TK> EnsureEditable(OwnerId transactionId);
        
    /// <summary>
    /// Sets the count.
    /// - A smaller count clears the slots it vacates, so that removed keys,
    ///   values and children are not kept alive by the node or by copies of it.
    /// - The caller reads a slot it vacates before it sets the count.
    /// </summary>
    public void SetCount(int newCount)
    {
        int old = Header.Count;
        if (newCount < old)
            ClearSlots(newCount, old);
        Header.Count = (byte)newCount;
    }

    /// <summary>Clears the slots of counts <paramref name="from"/> up to <paramref name="to"/>.</summary>
    protected abstract void ClearSlots(int from, int to);
    
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LeafNode<TK, TV> AsLeaf<TV>()
    {
        // Zero-overhead cast. Assumes you checked IsLeaf or know logic flow.
        return Unsafe.As<LeafNode<TK, TV>>(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public InternalNode<TK> AsInternal()
    {
        // Zero-overhead cast. Assumes you checked !IsLeaf or know logic flow.
        return Unsafe.As<InternalNode<TK>>(this);
    }
}

[NonUserCode]
public sealed class LeafNode<TK, TV> : Node<TK>
{
    public const int Capacity = 64;
    public const int MergeThreshold = 8;
    
    public TK[]? Keys;
    public TV[] Values;

    public LeafNode(OwnerId owner) : base(owner, NodeFlags.IsLeaf)
    {
        Keys = new TK[Capacity];
        Values = new TV[Capacity];
    }

    // Copy Constructor for CoW
    private LeafNode(LeafNode<TK, TV> original, OwnerId newOwner)
        : base(newOwner, original.Header.Flags)
    {
        Keys = new TK[Capacity];
        Values = new TV[Capacity];
        Header.Count = original.Header.Count;

        // Copy data
        Array.Copy(original.Keys!, Keys, original.Header.Count);
        Array.Copy(original.Values, Values, original.Header.Count);
    }

    public override Node<TK> EnsureEditable(OwnerId transactionId)
    {
        // CASE 1: Persistent Mode (transactionId is None).
        // We MUST create a copy, because we cannot distinguish "Shared Immutable Node (0)"
        // from "New Mutable Node (0)" based on ID alone.
        if (transactionId == OwnerId.None)
        {
            return new LeafNode<TK, TV>(this, OwnerId.None);
        }

        // CASE 2: Transient Mode.
        // If we own the node, return it.
        if (Header.Owner == transactionId)
        {
            return this;
        }

        // CASE 3: CoW needed (Ownership mismatch).
        return new LeafNode<TK, TV>(this, transactionId);
    }

    public override Span<TK> GetKeys()
    {
        return Keys.AsSpan(0, Header.Count);
    }

    public Span<TV> GetValues()
    {
        return Values.AsSpan(0, Header.Count);
    }

    protected override void ClearSlots(int from, int to)
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<TK>())
            Array.Clear(Keys!, from, to - from);
        if (RuntimeHelpers.IsReferenceOrContainsReferences<TV>())
            Array.Clear(Values, from, to - from);
    }
}

[NonUserCode]
public class InternalNode<TK> : Node<TK>
{
    public const int Capacity = 32;

    public KeyBuffer<TK> Keys;
    public NodeBuffer<TK> Children;

    public InternalNode(OwnerId owner, NodeFlags flags = NodeFlags.None) 
        : base(owner, flags)
    {
    }

    // Fixed CoW Constructor
    protected InternalNode(InternalNode<TK> original, OwnerId newOwner, NodeFlags flags)
        : base(newOwner, flags)
    {
        Header.Count = original.Header.Count;
        
        // Fast struct blit for both Keys and Children.
        // No loop required for InlineArrays!
        this.Keys = original.Keys;
        this.Children = original.Children;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<Node<TK>> GetChildren() 
    {
        // An internal node always has (Count + 1) children
        return MemoryMarshal.CreateSpan(ref Children[0]!, Header.Count + 1);
    }

    public override Span<TK> GetKeys() => MemoryMarshal.CreateSpan(ref Keys[0], Header.Count);

    /// A node of `n` keys has `n + 1` children, so the children cleared are
    /// those after slots `from` up to `to`.
    protected override void ClearSlots(int from, int to)
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<TK>())
            ((Span<TK>)Keys).Slice(from, to - from).Clear();
        ((Span<Node<TK>?>)Children).Slice(from + 1, to - from).Clear();
    }

    public override Node<TK> EnsureEditable(OwnerId transactionId)
    {
        if (transactionId == OwnerId.None) return new InternalNode<TK>(this, OwnerId.None, Header.Flags);
        if (Header.Owner == transactionId) return this;
        return new InternalNode<TK>(this, transactionId, Header.Flags);
    }
}

[StructLayout(LayoutKind.Auto, Pack = 1)]
[NonUserCode]
public readonly struct OwnerId(uint id, ushort gen) : IEquatable<OwnerId>
{
    private const int BatchSize = 100;

    // The max of allocated IDs globally.
    // Starts at 0, so the first batch reserves IDs 1 to 100.
    private static long _globalHighWaterMark;


    // These fields are unique to each thread. They initialize to 0/default.
    // The current ID value this thread is handing out.
    [ThreadStatic] private static long _localCurrentId;

    // How many IDs are left in this thread's current batch.
    [ThreadStatic] private static int _localRemaining;

    // ---------------------------------------------------------
    // Instance Data (6 Bytes)
    // ---------------------------------------------------------
    private readonly uint Id = id; // 4 bytes
    private readonly ushort Gen = gen; // 2 bytes

    /// <summary>
    ///     Generates the next unique OwnerId.
    ///     mostly non-blocking (thread-local), hits Interlocked only once per 100 IDs.
    /// </summary>
    public static OwnerId Next()
    {
        // We have IDs remaining in our local batch.
        // This executes with zero locking overhead.
        if (_localRemaining > 0)
        {
            _localRemaining--;
            var val = ++_localCurrentId;
            return new OwnerId((uint)val, (ushort)(val >> 32));
        }

        // SLOW PATH: We ran out (or this is the thread's first call).
        return NextBatch();
    }

    private static OwnerId NextBatch()
    {
        // Atomically reserve a new block of IDs from the global counter.
        // Only one thread contends for this cache line at a time.
        var reservedEnd = Interlocked.Add(ref _globalHighWaterMark, BatchSize);

        // Calculate the start of our new range.
        var reservedStart = reservedEnd - BatchSize + 1;

        // Reset the local cache.
        // We set _localCurrentId to (start - 1) so that the first increment
        // inside the logic below lands exactly on 'reservedStart'.
        _localCurrentId = reservedStart - 1;
        _localRemaining = BatchSize;

        // Perform the generation logic (same as Fast Path)
        _localRemaining--;
        var val = ++_localCurrentId;
        return new OwnerId((uint)val, (ushort)(val >> 32));
    }

    public static readonly OwnerId None = new(0, 0);

    public bool IsNone => Id == 0 && Gen == 0;

    public bool Equals(OwnerId other)
    {
        return Id == other.Id && Gen == other.Gen;
    }

    public override bool Equals(object? obj)
    {
        return obj is OwnerId other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Id, Gen);
    }

    public static bool operator ==(OwnerId left, OwnerId right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(OwnerId left, OwnerId right)
    {
        return !left.Equals(right);
    }
}
