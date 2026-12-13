using System.Reflection;
using Multiplayer.API;
using Multiplayer.Client;
using Multiplayer.Common;

namespace Tests;

public class SyncHotPathInvariantTests
{
    private static T? RoundTrip<T>(SyncSerialization ser, T? value, out byte[] bytes)
    {
        var writer = new ByteWriter();
        ser.WriteSync(writer, value);
        bytes = writer.ToArray();
        var reader = new ByteReader(bytes);
        var result = ser.ReadSync<T>(reader);
        Assert.That(reader.Left, Is.Zero, $"Unconsumed bytes for type {typeof(T)}");
        return result;
    }

    private class BaseItem { public int BaseVal; }
    private class SubItemA : BaseItem { public int AVal; }
    private class SubItemB : BaseItem { public int BVal; }
    private class SubItemBChild : SubItemB { public int BChildVal; }
    private class SubItemBChild2 : SubItemB { public int BChild2Val; }
    private interface IMarker { }
    private class MarkedItem : IMarker { }

    private static void SyncBaseItemMethod(SyncWorker sync, ref BaseItem item) => sync.Bind(ref item.BaseVal);
    private static void SyncSubItemAMethod(SyncWorker sync, ref SubItemA item) => sync.Bind(ref item.AVal);

    private static bool DeclineWithScratch(SyncWorker sync, ref object obj)
    {
        int scratch = 13;
        sync.Bind(ref scratch);
        return false;
    }

    // --- Bug #838 / #844: SyncWorkerEntry.Add(MethodInfo) for typed ref params ---

    [Test]
    public void SyncWorkerEntryAddMethodInfoWorksForTypedRefAndPromotedParent()
    {
        var tree = new SyncWorkerDictionaryTree();
        var subEntry = tree.GetOrAddEntry(typeof(SubItemA), isImplicit: true, shouldConstruct: true);
        subEntry.Add(typeof(SyncHotPathInvariantTests).GetMethod(nameof(SyncSubItemAMethod), BindingFlags.Static | BindingFlags.NonPublic)!);

        var baseEntry = tree.GetOrAddEntry(typeof(BaseItem), isImplicit: true, shouldConstruct: true);
        baseEntry.Add(typeof(SyncHotPathInvariantTests).GetMethod(nameof(SyncBaseItemMethod), BindingFlags.Static | BindingFlags.NonPublic)!);

        var ser = new SyncSerialization(new EmptyTypeHelper()) { syncTree = tree };
        var input = new SubItemA { BaseVal = 42, AVal = 99 };
        var output = RoundTrip(ser, input, out _)!;

        Assert.That(output.BaseVal, Is.EqualTo(42));
        Assert.That(output.AVal, Is.EqualTo(99));
    }

    // --- Registering two sibling implicit workers before their common base class ---

    [Test]
    public void SyncWorkerTreePreservesWorkersAndSubclassesWhenBaseAddedAfterSiblings()
    {
        var tree = new SyncWorkerDictionaryTree();

        tree.Add((SyncWorker sync, ref SubItemA x) => sync.Bind(ref x.AVal), isImplicit: true, shouldConstruct: true);
        tree.Add((SyncWorker sync, ref SubItemB x) => sync.Bind(ref x.BVal), isImplicit: true, shouldConstruct: true);
        tree.Add((SyncWorker sync, ref SubItemBChild x) => sync.Bind(ref x.BChildVal), isImplicit: true, shouldConstruct: true);
        tree.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal), isImplicit: true, shouldConstruct: true);

        var ser = new SyncSerialization(new EmptyTypeHelper()) { syncTree = tree };

        var a = RoundTrip(ser, new SubItemA { BaseVal = 1, AVal = 2 }, out _)!;
        Assert.That((a.BaseVal, a.AVal), Is.EqualTo((1, 2)));

        var b = RoundTrip(ser, new SubItemB { BaseVal = 10, BVal = 20 }, out _)!;
        Assert.That((b.BaseVal, b.BVal), Is.EqualTo((10, 20)));

        var bc = RoundTrip(ser, new SubItemBChild { BaseVal = 100, BVal = 200, BChildVal = 300 }, out _)!;
        Assert.That((bc.BaseVal, bc.BVal, bc.BChildVal), Is.EqualTo((100, 200, 300)));
    }

    // --- All 24 registration permutations x warm/cold cache (48 cases) ---

    [Test]
    public void SyncWorkerTreeIsOrderIndependentAcrossAll48Permutations()
    {
        int[][] permutations =
        [
            [0, 1, 2, 3], [0, 1, 3, 2], [0, 2, 1, 3], [0, 2, 3, 1], [0, 3, 1, 2], [0, 3, 2, 1],
            [1, 0, 2, 3], [1, 0, 3, 2], [1, 2, 0, 3], [1, 2, 3, 0], [1, 3, 0, 2], [1, 3, 2, 0],
            [2, 0, 1, 3], [2, 0, 3, 1], [2, 1, 0, 3], [2, 1, 3, 0], [2, 3, 0, 1], [2, 3, 1, 0],
            [3, 0, 1, 2], [3, 0, 2, 1], [3, 1, 0, 2], [3, 1, 2, 0], [3, 2, 0, 1], [3, 2, 1, 0]
        ];
        byte[] expectedBytes = [100, 0, 0, 0, 200, 0, 0, 0, 44, 1, 0, 0];

        foreach (var order in permutations)
        {
            foreach (bool warmCache in new[] { false, true })
            {
                var tree = new SyncWorkerDictionaryTree();
                foreach (int key in order)
                {
                    if (warmCache)
                        tree.TryGetValue(typeof(SubItemBChild), out _);

                    switch (key)
                    {
                        case 0: tree.Add((SyncWorker sync, ref SubItemA x) => sync.Bind(ref x.AVal), isImplicit: true, shouldConstruct: true); break;
                        case 1: tree.Add((SyncWorker sync, ref SubItemB x) => sync.Bind(ref x.BVal), isImplicit: true, shouldConstruct: true); break;
                        case 2: tree.Add((SyncWorker sync, ref SubItemBChild x) => sync.Bind(ref x.BChildVal), isImplicit: true, shouldConstruct: true); break;
                        case 3: tree.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal), isImplicit: true, shouldConstruct: true); break;
                    }
                }

                var ser = new SyncSerialization(new EmptyTypeHelper()) { syncTree = tree };
                var bc = RoundTrip(ser, new SubItemBChild { BaseVal = 100, BVal = 200, BChildVal = 300 }, out var payload)!;
                Assert.That(bc.BaseVal, Is.EqualTo(100), $"order={string.Join(",", order)} warm={warmCache}");
                Assert.That(bc.BVal, Is.EqualTo(200), $"order={string.Join(",", order)} warm={warmCache}");
                Assert.That(bc.BChildVal, Is.EqualTo(300), $"order={string.Join(",", order)} warm={warmCache}");
                Assert.That(payload, Is.EqualTo(expectedBytes), $"order={string.Join(",", order)} warm={warmCache}");
            }
        }
    }

    // --- Intermediate insertion above multiple sibling children ---

    [Test]
    public void SyncWorkerTreeIntermediateInsertionReparentsAllSiblingChildren()
    {
        var tree = new SyncWorkerDictionaryTree();
        tree.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal), isImplicit: true, shouldConstruct: true);
        tree.Add((SyncWorker sync, ref SubItemBChild x) => sync.Bind(ref x.BChildVal), isImplicit: true, shouldConstruct: true);
        tree.Add((SyncWorker sync, ref SubItemBChild2 x) => sync.Bind(ref x.BChild2Val), isImplicit: true, shouldConstruct: true);
        tree.Add((SyncWorker sync, ref SubItemB x) => sync.Bind(ref x.BVal), isImplicit: true, shouldConstruct: true);

        var ser = new SyncSerialization(new EmptyTypeHelper()) { syncTree = tree };

        var c1 = RoundTrip(ser, new SubItemBChild { BaseVal = 1, BVal = 2, BChildVal = 3 }, out _)!;
        Assert.That((c1.BaseVal, c1.BVal, c1.BChildVal), Is.EqualTo((1, 2, 3)));

        var c2 = RoundTrip(ser, new SubItemBChild2 { BaseVal = 4, BVal = 5, BChild2Val = 6 }, out _)!;
        Assert.That((c2.BaseVal, c2.BVal, c2.BChild2Val), Is.EqualTo((4, 5, 6)));
    }

    // --- Re-registering the same implicit root keeps it and its workers ---

    [Test]
    public void SyncWorkerTreeReregisteringSameImplicitRootPreservesRootAndWorkers()
    {
        var tree = new SyncWorkerDictionaryTree();
        tree.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal), isImplicit: true, shouldConstruct: false);
        var entry = tree.GetOrAddEntry(typeof(BaseItem), isImplicit: true, shouldConstruct: true);

        Assert.That(tree.TryGetValue(typeof(BaseItem), out var found), Is.True);
        Assert.That(found, Is.SameAs(entry));
        Assert.That(found.SyncWorkerCount, Is.EqualTo(1));
        Assert.That(found.shouldConstruct, Is.True);

        var ser = new SyncSerialization(new EmptyTypeHelper()) { syncTree = tree };
        var res = RoundTrip(ser, new BaseItem { BaseVal = 77 }, out _)!;
        Assert.That(res.BaseVal, Is.EqualTo(77));
    }

    // --- Cache coherence across tree mutations ---

    [Test]
    public void SyncWorkerTreeLookupReflectsSubsequentMutations()
    {
        var tree = new SyncWorkerDictionaryTree();
        tree.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal), isImplicit: true, shouldConstruct: true);

        Assert.That(tree.TryGetValue(typeof(SubItemA), out var before), Is.True);
        Assert.That(before.type, Is.EqualTo(typeof(BaseItem)));
        Assert.That(tree.TryGetValue(typeof(MarkedItem), out _), Is.False);

        tree.Add((SyncWorker sync, ref SubItemA x) => sync.Bind(ref x.AVal), isImplicit: true, shouldConstruct: true);
        tree.Add((SyncWorker sync, ref IMarker x) => { }, isImplicit: true, shouldConstruct: false);

        Assert.That(tree.TryGetValue(typeof(SubItemA), out var afterSub), Is.True);
        Assert.That(afterSub.type, Is.EqualTo(typeof(SubItemA)));
        Assert.That(tree.TryGetValue(typeof(MarkedItem), out var afterMarker), Is.True);
        Assert.That(afterMarker.type, Is.EqualTo(typeof(IMarker)));
    }

    // --- Fallback rewinds only current handler and preserves parent output ---

    [Test]
    public void SyncWorkerFallbackRewindsOnlyCurrentHandlerAndPreservesParent()
    {
        var tree = new SyncWorkerDictionaryTree();
        tree.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal), isImplicit: true, shouldConstruct: true);
        tree.Add((SyncWorker sync, ref SubItemA x) => sync.Bind(ref x.AVal), isImplicit: true, shouldConstruct: true);
        tree[typeof(SubItemA)].Add(typeof(SyncHotPathInvariantTests).GetMethod(nameof(DeclineWithScratch), BindingFlags.NonPublic | BindingFlags.Static)!);

        var ser = new SyncSerialization(new EmptyTypeHelper()) { syncTree = tree };
        var result = RoundTrip(ser, new SubItemA { BaseVal = 10, AVal = 20 }, out var payload)!;

        Assert.That(payload, Is.EqualTo(new byte[] { 10, 0, 0, 0, 20, 0, 0, 0 }));
        Assert.That((result.BaseVal, result.AVal), Is.EqualTo((10, 20)));
    }

    // --- Merge preserves both registration orders, source trees, and explicit vs implicit separation ---

    [TestCase(true)]
    [TestCase(false)]
    public void SyncWorkerTreeMergePreservesOrderAndSourceTrees(bool reverse)
    {
        var child = new SyncWorkerDictionaryTree();
        var root = new SyncWorkerDictionaryTree();
        child.Add((SyncWorker sync, ref SubItemA x) => sync.Bind(ref x.AVal), isImplicit: true, shouldConstruct: true);
        root.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal), isImplicit: true, shouldConstruct: true);

        var tree = reverse ? SyncWorkerDictionaryTree.Merge(root, child) : SyncWorkerDictionaryTree.Merge(child, root);
        Assert.That(tree.GetOrAddEntry(typeof(SubItemA), isImplicit: true, shouldConstruct: true).type, Is.EqualTo(typeof(SubItemA)));

        var ser = new SyncSerialization(new EmptyTypeHelper()) { syncTree = tree };
        var result = RoundTrip(ser, new SubItemA { BaseVal = 10, AVal = 20 }, out var payload)!;
        Assert.That(payload, Is.EqualTo(new byte[] { 10, 0, 0, 0, 20, 0, 0, 0 }));
        Assert.That((result.BaseVal, result.AVal), Is.EqualTo((10, 20)));

        Assert.That(root[typeof(SubItemA)].type, Is.EqualTo(typeof(BaseItem)));
        Assert.That(child[typeof(SubItemA)].type, Is.EqualTo(typeof(SubItemA)));
        Assert.That(child.TryGetValue(typeof(BaseItem), out _), Is.False);
    }

    [Test]
    public void SyncWorkerTreeMergeAvoidsExplicitVsImplicitCollisions()
    {
        var explicitTree = new SyncWorkerDictionaryTree();
        explicitTree.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal), isImplicit: false, shouldConstruct: true);

        var implicitTree = new SyncWorkerDictionaryTree();
        implicitTree.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal), isImplicit: true, shouldConstruct: true);
        implicitTree.Add((SyncWorker sync, ref SubItemA x) => sync.Bind(ref x.AVal), isImplicit: true, shouldConstruct: true);

        var merged = SyncWorkerDictionaryTree.Merge(explicitTree, implicitTree);
        var ser = new SyncSerialization(new EmptyTypeHelper()) { syncTree = merged };

        var sub = RoundTrip(ser, new SubItemA { BaseVal = 7, AVal = 8 }, out var payload)!;
        Assert.That(payload, Is.EqualTo(new byte[] { 7, 0, 0, 0, 8, 0, 0, 0 }));
        Assert.That((sub.BaseVal, sub.AVal), Is.EqualTo((7, 8)));

        // Source explicit entry was not mutated with implicit workers
        Assert.That(explicitTree[typeof(BaseItem)].SyncWorkerCount, Is.EqualTo(1));
    }

    // --- Direct SyncWorkerEntry.Add(SyncWorkerEntry) supertype branch ---

    [Test]
    public void SyncWorkerEntryAddSupertypePreservesSubclassesAndWorkers()
    {
        // Root supertype add: SubItemA + BaseItem(with SubItemB child)
        var subA = new SyncWorkerEntry(typeof(SubItemA), shouldConstruct: true);
        subA.Add((SyncWorker sync, ref SubItemA x) => sync.Bind(ref x.AVal));

        var baseEntry = new SyncWorkerEntry(typeof(BaseItem), shouldConstruct: true);
        baseEntry.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal));
        var subB = baseEntry.Add(typeof(SubItemB), toAddConstruct: true)!;
        subB.Add((SyncWorker sync, ref SubItemB x) => sync.Bind(ref x.BVal));

        subA.Add(baseEntry);

        Assert.That(subA.type, Is.EqualTo(typeof(BaseItem)));
        Assert.That(subA.GetClosest(typeof(SubItemA))?.type, Is.EqualTo(typeof(SubItemA)));
        Assert.That(subA.GetClosest(typeof(SubItemB))?.type, Is.EqualTo(typeof(SubItemB)));

        // Non-root supertype add: insert SubItemB above SubItemBChild under BaseItem
        var root = new SyncWorkerEntry(typeof(BaseItem), shouldConstruct: true);
        root.Add((SyncWorker sync, ref BaseItem x) => sync.Bind(ref x.BaseVal));
        var leaf = root.Add(typeof(SubItemBChild), toAddConstruct: true)!;
        leaf.Add((SyncWorker sync, ref SubItemBChild x) => sync.Bind(ref x.BChildVal));

        var mid = new SyncWorkerEntry(typeof(SubItemB), shouldConstruct: true);
        mid.Add((SyncWorker sync, ref SubItemB x) => sync.Bind(ref x.BVal));
        var leaf2 = mid.Add(typeof(SubItemBChild2), toAddConstruct: true)!;
        leaf2.Add((SyncWorker sync, ref SubItemBChild2 x) => sync.Bind(ref x.BChild2Val));

        leaf.Add(mid);

        Assert.That(root.GetClosest(typeof(SubItemB))?.type, Is.EqualTo(typeof(SubItemB)));
        Assert.That(root.GetClosest(typeof(SubItemBChild))?.type, Is.EqualTo(typeof(SubItemBChild)));
        Assert.That(root.GetClosest(typeof(SubItemBChild2))?.type, Is.EqualTo(typeof(SubItemBChild2)));
    }

    // --- Direct SyncWorkerEntry.Add(Type) / Add(SyncWorkerEntry) invalidates tree lookup cache ---

    [Test]
    public void SyncWorkerTreeCacheInvalidatesAfterDirectEntryAdd()
    {
        var tree = new SyncWorkerDictionaryTree();
        var baseEntry = tree.GetOrAddEntry(typeof(BaseItem), isImplicit: true, shouldConstruct: true);

        // Warm cache for SubItemA and SubItemB -> both resolve to BaseItem
        Assert.That(tree.TryGetValue(typeof(SubItemA), out var beforeA), Is.True);
        Assert.That(beforeA.type, Is.EqualTo(typeof(BaseItem)));
        Assert.That(tree.TryGetValue(typeof(SubItemB), out var beforeB), Is.True);
        Assert.That(beforeB.type, Is.EqualTo(typeof(BaseItem)));

        // Mutate directly via public SyncWorkerEntry.Add(Type)
        baseEntry.Add(typeof(SubItemA), toAddConstruct: true);
        Assert.That(tree.TryGetValue(typeof(SubItemA), out var afterA), Is.True);
        Assert.That(afterA.type, Is.EqualTo(typeof(SubItemA)));

        // Mutate directly via public SyncWorkerEntry.Add(SyncWorkerEntry)
        baseEntry.Add(new SyncWorkerEntry(typeof(SubItemB), shouldConstruct: true));
        Assert.That(tree.TryGetValue(typeof(SubItemB), out var afterB), Is.True);
        Assert.That(afterB.type, Is.EqualTo(typeof(SubItemB)));
    }

    private sealed class EmptyTypeHelper : SyncTypeHelper
    {
        public override List<Type> GetImplementations(Type baseType) => [];
    }
}
