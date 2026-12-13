using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Multiplayer.API;

namespace Multiplayer.Client;

public class SyncWorkerEntry
{
    delegate bool SyncWorkerDelegate(SyncWorker sync, ref object? obj);
    delegate void SyncWorkerDelegateNoReturn(SyncWorker sync, ref object? obj);

    public Type type;
    public MethodInfo addGenericMethod;
    public bool shouldConstruct;
    private List<SyncWorkerDelegate> syncWorkers;
    private List<SyncWorkerEntry> subclasses = [];
    private SyncWorkerEntry? parent;
    internal SyncWorkerDictionaryTree? owner;

    public int SyncWorkerCount => syncWorkers.Count;

    private static readonly MethodInfo AddGenericMethodDefinition = typeof(SyncWorkerEntry)
        .GetMethods()
        .First(m => m.Name == nameof(Add) && m.IsGenericMethodDefinition);

    public SyncWorkerEntry(Type type, bool shouldConstruct = false)
    {
        this.type = type;
        syncWorkers = new List<SyncWorkerDelegate>();
        this.shouldConstruct = shouldConstruct;

        if (type != typeof(object))
            addGenericMethod = AddGenericMethodDefinition.MakeGenericMethod(type);
    }

    public SyncWorkerEntry(SyncWorkerEntry other)
    {
        type = other.type;
        addGenericMethod = other.addGenericMethod;
        syncWorkers = other.syncWorkers;
        subclasses = other.subclasses;
        shouldConstruct = other.shouldConstruct;

        foreach (var sub in subclasses)
            sub.parent = this;
    }

    public void Add(MethodInfo method)
    {
        if (method.ReturnType == typeof(void))
        {
            if (type == typeof(object)) {
                SyncWorkerDelegateNoReturn func = (SyncWorkerDelegateNoReturn)Delegate.CreateDelegate(typeof(SyncWorkerDelegateNoReturn), method);
                Add((SyncWorker sync, ref object? obj) =>
                {
                    func(sync, ref obj);
                    return true;
                }, true);
                return;
            }
            else
            {
                var delegateType = typeof(SyncWorkerDelegate<>).MakeGenericType(this.type);
                var func = Delegate.CreateDelegate(delegateType, method);
                addGenericMethod.Invoke(this, [func]);
            }
        }
        else
        {
            Add((SyncWorkerDelegate)Delegate.CreateDelegate(typeof(SyncWorkerDelegate), method), false);
        }
    }

    public void Add<T>(SyncWorkerDelegate<T> func)
    {
        Add((SyncWorker sync, ref object? obj) => {
            var obj2 = (T?) obj;
            func(sync, ref obj2);
            obj = obj2;
            return true;
        });
    }

    private void Add(SyncWorkerDelegate sync, bool append = true)
    {
        if (append)
            syncWorkers.Add(sync);
        else
            syncWorkers.Insert(0, sync);
    }

    public bool Invoke(SyncWorker worker, ref object? obj)
    {
        parent?.Invoke(worker, ref obj);
        int start = worker switch
        {
            ReadingSyncWorker r => r.Reader.Position,
            WritingSyncWorker w => w.Writer.Position,
            _ => 0
        };

        for (int i = 0; i < syncWorkers.Count; i++) {
            if (syncWorkers[i](worker, ref obj))
                return true;

            if (worker is ReadingSyncWorker reader) {
                reader.Reader.Seek(start);
            } else if (worker is WritingSyncWorker writer) {
                writer.Writer.SetLength(start);
            }
        }

        return false;
    }

    internal void CopyWorkersInto(SyncWorkerEntry target)
    {
        if (shouldConstruct)
            target.shouldConstruct = true;
        target.syncWorkers.AddRange(syncWorkers);
    }

    internal void CopyImplicitInto(SyncWorkerDictionaryTree target)
    {
        var entry = target.GetOrAddImplicitEntry(type, shouldConstruct);
        CopyWorkersInto(entry);
        foreach (var child in subclasses)
            child.CopyImplicitInto(target);
    }

    private void NotifyStructureChanged()
    {
        var root = this;
        while (root.parent != null)
            root = root.parent;
        root.owner?.InvalidateCache();
    }

    public void Add(SyncWorkerEntry other)
    {
        if (other.type == type)
        {
            if (other.shouldConstruct)
                shouldConstruct = true;
            syncWorkers.AddRange(other.syncWorkers);
            foreach (var sub in other.subclasses)
                Add(sub);
            NotifyStructureChanged();
            return;
        }

        if (type.IsAssignableFrom(other.type))
        {
            for (int i = 0; i < subclasses.Count; i++)
            {
                if (subclasses[i].type.IsAssignableFrom(other.type))
                {
                    subclasses[i].Add(other);
                    return;
                }
            }

            for (int i = subclasses.Count - 1; i >= 0; i--)
            {
                if (other.type.IsAssignableFrom(subclasses[i].type))
                {
                    var child = subclasses[i];
                    subclasses.RemoveAt(i);
                    other.Add(child);
                }
            }

            other.owner = null;
            other.parent = this;
            subclasses.Add(other);
            NotifyStructureChanged();
            return;
        }

        SyncWorkerEntry? newEntry = Add(other.type, parent, other.shouldConstruct);
        if (newEntry != null)
        {
            newEntry.syncWorkers.AddRange(other.syncWorkers);
            foreach (var sub in other.subclasses)
                newEntry.Add(sub);
            NotifyStructureChanged();
        }
    }

    public SyncWorkerEntry? Add(Type toAddType, bool toAddConstruct = false)
    {
        var res = Add(toAddType, null, toAddConstruct);
        if (res != null)
            NotifyStructureChanged();
        return res;
    }

    private SyncWorkerEntry? Add(Type toAddType, SyncWorkerEntry? toAddParent, bool toAddConstruct)
    {
        if (toAddType == type) {
            if (toAddConstruct) {
                shouldConstruct = true;
            }

            return this;
        }

        if (toAddType.IsAssignableFrom(type)) // New is parent
        {
            if (toAddParent != null) {
                List<SyncWorkerEntry> parentSubclasses = toAddParent.subclasses;
                SyncWorkerEntry newEntry = new SyncWorkerEntry(toAddType, toAddConstruct)
                {
                    parent = toAddParent
                };

                parent = newEntry;
                newEntry.subclasses.Add(this);

                parentSubclasses[parentSubclasses.IndexOf(this)] = newEntry;
                return newEntry;
            } else
            {
                // Copy this into new child entry
                SyncWorkerEntry newEntry = new SyncWorkerEntry(this);

                // Make this into parent
                type = toAddType;
                addGenericMethod = toAddType != typeof(object) ? AddGenericMethodDefinition.MakeGenericMethod(toAddType) : null!;
                shouldConstruct = toAddConstruct;
                syncWorkers = [];
                subclasses = [newEntry];
                newEntry.parent = this;

                return this;
            }
        }

        if (type.IsAssignableFrom(toAddType)) // New is child
        {
            // Try add as child of a child
            for (int i = 0; i < subclasses.Count; i++) {
                SyncWorkerEntry? res = subclasses[i].Add(toAddType, this, toAddConstruct);
                if (res != null)
                {
                    // Reparent any remaining sibling subclasses that belong under the newly inserted intermediate node
                    if (res.parent == this)
                    {
                        for (int j = subclasses.Count - 1; j >= 0; j--)
                        {
                            var sibling = subclasses[j];
                            if (sibling != res && toAddType.IsAssignableFrom(sibling.type))
                            {
                                subclasses.RemoveAt(j);
                                res.Add(sibling);
                            }
                        }
                    }

                    return res;
                }
            }

            // Make into new child of this
            var newEntry = new SyncWorkerEntry(toAddType, toAddConstruct)
            {
                parent = this
            };
            subclasses.Add(newEntry);

            return newEntry;
        }

        return null;
    }

    public SyncWorkerEntry? GetClosest(Type queryType)
    {
        if (type.IsAssignableFrom(queryType)) {
            int len = subclasses.Count;

            for (int i = 0; i < len; i++) {
                SyncWorkerEntry? res = subclasses[i].GetClosest(queryType);

                if (res != null)
                    return res;
            }

            return this;
        }

        return null;
    }

    internal void PrintStructureInternal(int level, StringBuilder str)
    {
        str.Append(' ', 4 * level);
        str.Append(type);

        if (subclasses.Count == 0) {
            str.AppendLine();
            return;
        }

        str.AppendLine(" ┓ ");

        for (int i = 0; i < subclasses.Count; i++)
            subclasses[i].PrintStructureInternal(level + 1, str);
    }
}
