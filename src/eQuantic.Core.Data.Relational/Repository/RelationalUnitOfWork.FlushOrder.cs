using eQuantic.Core.Data.Repository;

namespace eQuantic.Core.Data.Relational.Repository;

public abstract partial class RelationalUnitOfWork
{
    /// <summary>
    ///     The writes with each insert held back until the updates and deletes of its table that follow it are written, since
    ///     any of them may free a unique value the new row takes (the row that held an address, the open invitation it
    ///     replaces): an insert only ever takes values, a delete only ever frees them, and what an update frees is not known
    ///     here, as the unit of work keeps no original values.
    ///     <para>
    ///         A write that holds a held row's key references that row, or is about it, whether or not the model declares the
    ///         foreign key: an insert is held along with it, and an update or a delete has it written first. Everything else
    ///         keeps its order, updates and deletes among themselves included, so a commit that leaned on the staged order
    ///         for a foreign key the model does not know still can. A value that only happens to equal a held row's key costs
    ///         that row its wait, never the row another one needs.
    ///     </para>
    /// </summary>
    private static List<PendingWrite> InsertsAfterWhatFreesTheirValues(List<PendingWrite> writes)
    {
        // The updates and deletes each table still has to write; an insert waits for its own table's.
        var freeing = new Dictionary<string, int>(StringComparer.Ordinal);
        var waits = false;
        for (var index = writes.Count - 1; index >= 0; index--)
        {
            var table = writes[index].Configuration.TableName;
            if (writes[index].Kind == PendingWriteKind.Insert)
            {
                waits |= freeing.ContainsKey(table);
            }
            else
            {
                freeing[table] = freeing.GetValueOrDefault(table) + 1;
            }
        }

        if (!waits)
        {
            return writes;
        }

        var held = new HeldInserts(writes.Count);
        foreach (var write in writes)
        {
            var table = write.Configuration.TableName;
            var references = held.ReferencedBy(write);
            if (write.Kind == PendingWriteKind.Insert)
            {
                if (references.Count > 0 || freeing.GetValueOrDefault(table) > 0)
                {
                    held.Hold(write, references);
                }
                else
                {
                    held.Ordered.Add(write);
                }

                continue;
            }

            held.Release(references);
            held.Ordered.Add(write);
            if (--freeing[table] == 0)
            {
                freeing.Remove(table);
                held.ReleaseUnless(freeing.ContainsKey);
            }
        }

        return held.Ordered;
    }

    /// <summary>The inserts waiting to be written, found by the key of the row each one adds.</summary>
    private sealed class HeldInserts(int capacity)
    {
        private readonly List<(PendingWrite Write, IReadOnlyCollection<int> References, object?[] Key)> _held = [];
        private readonly Dictionary<object, List<int>> _byKey = [];
        private readonly HashSet<Type> _keyTypes = [];
        private readonly HashSet<int> _released = [];

        /// <summary>The writes in the order they are sent.</summary>
        public List<PendingWrite> Ordered { get; } = new(capacity);

        /// <summary>The held rows whose key the write holds: the rows it references, and its own.</summary>
        public IReadOnlyCollection<int> ReferencedBy(PendingWrite write)
        {
            if (_byKey.Count == 0)
            {
                return [];
            }

            var values = new HashSet<object>();
            foreach (var column in write.Configuration.Columns)
            {
                // Only a column of a key's type can hold one; reading the others would convert values for nothing.
                if (_keyTypes.Contains(Underlying(column.StoredType)) && column.Read(write.Entity) is { } value)
                {
                    values.Add(value);
                }
            }

            // A row with a composite key is referenced by all of its parts together.
            var references = new SortedSet<int>();
            foreach (var value in values)
            {
                foreach (var index in _byKey.GetValueOrDefault(value) ?? [])
                {
                    if (!_released.Contains(index) && _held[index].Key.All(part => part is not null && values.Contains(part)))
                    {
                        references.Add(index);
                    }
                }
            }

            return references;
        }

        public void Hold(PendingWrite write, IReadOnlyCollection<int> references)
        {
            // A key the store generates is not known until the row is written, so nothing in this flush can hold it.
            var configuration = write.Configuration;
            var key = configuration.KeyIsGenerated ? [] : configuration.Keys.Select(part => part.Read(write.Entity)).ToArray();
            if (key.FirstOrDefault() is { } first)
            {
                if (!_byKey.TryGetValue(first, out var rows))
                {
                    _byKey[first] = rows = [];
                }

                rows.Add(_held.Count);
                _keyTypes.UnionWith(configuration.Keys.Select(part => Underlying(part.StoredType)));
            }

            _held.Add((write, references, key));
        }

        /// <summary>Writes the given rows now, each after the held rows it references itself.</summary>
        public void Release(IReadOnlyCollection<int> rows)
        {
            if (rows.Count == 0)
            {
                return;
            }

            var needed = new SortedSet<int>();
            var open = new Stack<int>(rows);
            while (open.TryPop(out var index))
            {
                if (!_released.Contains(index) && needed.Add(index))
                {
                    foreach (var reference in _held[index].References)
                    {
                        open.Push(reference);
                    }
                }
            }

            // A row references only rows held before it, so their order is the order they were held in.
            foreach (var index in needed)
            {
                Write(index);
            }
        }

        /// <summary>Writes every row that waits neither for its table nor for a row that still waits.</summary>
        public void ReleaseUnless(Func<string, bool> tableWaits)
        {
            for (var index = 0; index < _held.Count; index++)
            {
                if (!_released.Contains(index) && !tableWaits(_held[index].Write.Configuration.TableName)
                                               && _held[index].References.All(_released.Contains))
                {
                    Write(index);
                }
            }
        }

        private void Write(int index)
        {
            _released.Add(index);
            Ordered.Add(_held[index].Write);
        }

        private static Type Underlying(Type type) => Nullable.GetUnderlyingType(type) ?? type;
    }

    /// <summary>
    ///     The refusal of a taken key, for a commit where the order of its writes may be why: one that updates a row and
    ///     updates or deletes another of the same table says how such writes run, since no order lets two rows exchange a
    ///     unique value.
    /// </summary>
    private static DuplicateKeyException? OrderedRefusal(IEnumerable<PendingWrite> writes, DuplicateKeyException refusal) =>
        writes.Where(write => write.Kind != PendingWriteKind.Insert)
            .GroupBy(write => write.Configuration.TableName)
            .Any(table => table.Count() > 1 && table.Any(write => write.Kind == PendingWriteKind.Update))
            ? new DuplicateKeyException(
                refusal.Message + " The commit writes several rows of one table: its updates and deletes run in the order they were " +
                "staged, so stage the one that frees a unique value before the one that takes it. Two rows cannot exchange a " +
                "unique value in one commit: give one of them another value first.",
                refusal.ConstraintName, refusal.InnerException)
            : null;
}
