using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Multiplayer.API;
using Multiplayer.Common;
using Multiplayer.Common.Util;

namespace Multiplayer.Client;

public class SyncWorkerDictionaryTree : SyncWorkerDictionary
{
    protected readonly List<SyncWorkerEntry> implicitEntries = [];
    protected readonly List<SyncWorkerEntry> interfaceEntries = [];
    private readonly ConcurrentDictionary<Type, SyncWorkerEntry?> resolvedCache = new();

    internal void InvalidateCache() => resolvedCache.Clear();

    protected override SyncWorkerEntry AddExplicit(Type type, bool shouldConstruct = false)
    {
        resolvedCache.Clear();
        return base.AddExplicit(type, shouldConstruct);
    }

    private SyncWorkerEntry GetOrAddExplicitEntry(Type type, bool shouldConstruct)
    {
        if (explicitEntries.TryGetValue(type, out var entry)) {
            if (shouldConstruct)
                entry.shouldConstruct = true;
            return entry;
        }

        return AddExplicit(type, shouldConstruct);
    }

    private SyncWorkerEntry GetOrAddInterfaceEntry(Type type, bool shouldConstruct)
    {
        var interfaceEntry = interfaceEntries.FirstOrDefault(i => i.type == type);

        if (interfaceEntry == null) {
            interfaceEntry = new SyncWorkerEntry(type, shouldConstruct) { owner = this };
            interfaceEntries.Add(interfaceEntry);
            resolvedCache.Clear();
        } else if (shouldConstruct) {
            interfaceEntry.shouldConstruct = true;
        }

        return interfaceEntry;
    }

    internal SyncWorkerEntry GetOrAddImplicitEntry(Type type, bool shouldConstruct)
    {
        var entry = implicitEntries.FirstOrDefault(i => i.type == type);
        if (entry != null && shouldConstruct)
            entry.shouldConstruct = true;

        Stack<SyncWorkerEntry> toRemove = new Stack<SyncWorkerEntry>();

        foreach (var e in implicitEntries) {
            if (e == entry)
                continue;

            if (type.IsAssignableFrom(e.type) || e.type.IsAssignableFrom(type)) {
                if (entry != null) {
                    entry.Add(e);
                    toRemove.Push(e);
                    continue;
                }
                entry = e.Add(type, shouldConstruct);
            }
        }

        if (entry == null) {
            entry = new SyncWorkerEntry(type, shouldConstruct) { owner = this };
            implicitEntries.Add(entry);
            resolvedCache.Clear();
            return entry;
        }

        foreach (var e in toRemove) {
            implicitEntries.Remove(e);
        }

        resolvedCache.Clear();
        return entry;
    }

    public SyncWorkerEntry GetOrAddEntry(Type type, bool isImplicit = false, bool shouldConstruct = false)
    {
        if (explicitEntries.TryGetValue(type, out SyncWorkerEntry explicitEntry)) {
            return explicitEntry;
        }

        if (!isImplicit) {
            return AddExplicit(type, shouldConstruct);
        }

        if (type.IsInterface) {
            return GetOrAddInterfaceEntry(type, shouldConstruct);
        }

        return GetOrAddImplicitEntry(type, shouldConstruct);
    }

    public void Add<T>(SyncWorkerDelegate<T> action, bool isImplicit = false, bool shouldConstruct = false)
    {
        var entry = GetOrAddEntry(typeof(T), isImplicit: isImplicit, shouldConstruct: shouldConstruct);
        entry.Add(action);
    }

    public void Add<T>(Action<ByteWriter, T> writer, Func<ByteReader, T> reader, bool isImplicit = false, bool shouldConstruct = false)
    {
        var entry = GetOrAddEntry(typeof(T), isImplicit: isImplicit, shouldConstruct: shouldConstruct);
        entry.Add(GetDelegate(writer, reader));
    }

    public override bool TryGetValue(Type type, out SyncWorkerEntry syncWorkerEntry)
    {
        if (explicitEntries.TryGetValue(type, out syncWorkerEntry))
            return true;

        if (resolvedCache.TryGetValue(type, out syncWorkerEntry!))
            return syncWorkerEntry != null;

        syncWorkerEntry = ResolveImplicitOrInterface(type)!;
        resolvedCache[type] = syncWorkerEntry;
        return syncWorkerEntry != null;
    }

    private SyncWorkerEntry? ResolveImplicitOrInterface(Type type)
    {
        for (int i = 0; i < implicitEntries.Count; i++)
        {
            var match = implicitEntries[i].GetClosest(type);
            if (match != null)
                return match;
        }

        for (int i = 0; i < interfaceEntries.Count; i++)
        {
            var match = interfaceEntries[i].GetClosest(type);
            if (match != null)
                return match;
        }

        return null;
    }

    public override IEnumerator<SyncWorkerEntry> GetEnumerator()
    {
        return explicitEntries.Values.Union(implicitEntries).Union(interfaceEntries).GetEnumerator();
    }

    public override string PrintStructure()
    {
        StringBuilder str = new StringBuilder();
        str.AppendLine("Explicit: ");
        foreach (var e in explicitEntries.Values) {
            e.PrintStructureInternal(0, str);
        }
        str.AppendLine();
        str.AppendLine("Implicit: ");
        foreach (var e in implicitEntries) {
            e.PrintStructureInternal(0, str);
        }
        str.AppendLine();
        str.AppendLine("Interface: ");
        foreach (var e in interfaceEntries) {
            e.PrintStructureInternal(0, str);
        }

        return str.ToString();
    }

    public static SyncWorkerDictionaryTree Merge(params SyncWorkerDictionaryTree[] trees)
    {
        var tree = new SyncWorkerDictionaryTree();

        foreach (var t in trees) {
            foreach (var (type, entry) in t.explicitEntries)
                entry.CopyWorkersInto(tree.GetOrAddExplicitEntry(type, entry.shouldConstruct));
            foreach (var entry in t.implicitEntries)
                entry.CopyImplicitInto(tree);
            foreach (var entry in t.interfaceEntries)
                entry.CopyWorkersInto(tree.GetOrAddInterfaceEntry(entry.type, entry.shouldConstruct));
        }

        return tree;
    }
}
