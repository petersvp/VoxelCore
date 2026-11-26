using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace PiDev.VoxelCore
{
    /// <summary>A 3D chunk that stores only cells different from its default value.</summary>
    /// <remarks>Assigning the default removes a stored entry. TrySet returns whether it changed storage for a default assignment. Cell operations may run concurrently; callers must coordinate changes to Size or DefaultValue and optimization or conversion with writes.</remarks>
    /// <example><![CDATA[
    /// var chunk = new SparseChunk3D<byte, int>(16, 0);
    /// chunk[2, 3, 4] = 7;
    /// IChunk3D<int>? optimized = chunk.Optimize(0); // Null means this chunk can be discarded.
    /// ]]></example>
    public class SparseChunk3D<K, T> : IChunk3D<T> where K : unmanaged
    {
        private readonly struct Cell
        {
            public readonly T value;
            public Cell(T value) { this.value = value; }
        }

        private readonly ConcurrentDictionary<int, Cell>? byteTiles = null;
        private readonly ConcurrentDictionary<long, Cell>? shortTiles = null;
        private readonly ConcurrentDictionary<(K, K, K), Cell>? wideTiles = null;
        /// <summary>Comparer used for default values and frequency counting.</summary>
        public IEqualityComparer<T> Comparer { get; }
        /// <summary>Optional whole-chunk serializer.</summary>
        public GenericSerializer<IChunk3D<T>>? Serializer { get; set; }
        /// <summary>Backing field for DefaultValue.</summary>
        public T defaultValue;
        /// <summary>Value returned for cells absent from the sparse dictionary.</summary>
        public T DefaultValue { get => defaultValue; set => defaultValue = value; }
        /// <summary>Caller-owned metadata carried into converted chunks.</summary>
        public object userdata { get; set; }

        /// <summary>Side length of this cubic chunk.</summary>
        public int Size { get; set; }
        public bool IsEmpty() =>
            (byteTiles == null || byteTiles.IsEmpty) &&
            (shortTiles == null || shortTiles.IsEmpty) &&
            (wideTiles == null || wideTiles.IsEmpty);

        private int StoredCount =>
            byteTiles != null ? byteTiles.Count :
            shortTiles != null ? shortTiles.Count :
            wideTiles?.Count ?? 0;
        
        /// <summary>Creates an initially empty sparse chunk.</summary>
        public SparseChunk3D(int size, T defaultValue,
            IEqualityComparer<T>? comparer = null, GenericSerializer<IChunk3D<T>>? serializer = null)
        {
            Size = size;
            DefaultValue = defaultValue;
            Comparer = comparer ?? EqualityComparer<T>.Default;
            Serializer = serializer;
            int keySize;
            unsafe { keySize = sizeof(K); }
            if (keySize == 1) byteTiles = new ConcurrentDictionary<int, Cell>();
            else if (keySize == 2) shortTiles = new ConcurrentDictionary<long, Cell>();
            else wideTiles = new ConcurrentDictionary<(K, K, K), Cell>();
        }

        /// <summary>Reads a local cell, or stores/removes it when assigned a non-default/default value.</summary>
        /// <remarks>Coordinates are unrestricted within the range representable by K.</remarks>
        public T this[int x, int y, int z]
        {
            get
            {
                return TryGetStored(ToKey(x), ToKey(y), ToKey(z), out Cell cell) ? cell.value : DefaultValue;
            }
            set
            {
                K X = ToKey(x), Y = ToKey(y), Z = ToKey(z);
                if (Comparer.Equals(value, DefaultValue)) RemoveStored(X, Y, Z);
                else Store(X, Y, Z, new Cell(value));
            }
        }

        private static K ToKey(int coordinate) => (K)Convert.ChangeType(coordinate, typeof(K));

        private static int ToCoordinate(K key) => (int)Convert.ChangeType(key, typeof(int));

        private bool TryGetStored(K x, K y, K z, out Cell cell)
        {
            if (byteTiles != null)
            {
                var key = new ChunkKey4
                {
                    x = unchecked((sbyte)ToCoordinate(x)),
                    y = unchecked((sbyte)ToCoordinate(y)),
                    z = unchecked((sbyte)ToCoordinate(z))
                };
                return byteTiles.TryGetValue(key.value, out cell);
            }
            if (shortTiles != null)
            {
                var key = new ChunkKey8
                {
                    x = unchecked((short)ToCoordinate(x)),
                    y = unchecked((short)ToCoordinate(y)),
                    z = unchecked((short)ToCoordinate(z))
                };
                return shortTiles.TryGetValue(key.value, out cell);
            }
            return wideTiles!.TryGetValue((x, y, z), out cell);
        }

        private void Store(K x, K y, K z, Cell cell)
        {
            if (byteTiles != null)
            {
                var key = new ChunkKey4
                {
                    x = unchecked((sbyte)ToCoordinate(x)),
                    y = unchecked((sbyte)ToCoordinate(y)),
                    z = unchecked((sbyte)ToCoordinate(z))
                };
                byteTiles[key.value] = cell;
            }
            else if (shortTiles != null)
            {
                var key = new ChunkKey8
                {
                    x = unchecked((short)ToCoordinate(x)),
                    y = unchecked((short)ToCoordinate(y)),
                    z = unchecked((short)ToCoordinate(z))
                };
                shortTiles[key.value] = cell;
            }
            else wideTiles![(x, y, z)] = cell;
        }

        private bool RemoveStored(K x, K y, K z)
        {
            if (byteTiles != null)
            {
                var key = new ChunkKey4
                {
                    x = unchecked((sbyte)ToCoordinate(x)),
                    y = unchecked((sbyte)ToCoordinate(y)),
                    z = unchecked((sbyte)ToCoordinate(z))
                };
                return byteTiles.TryRemove(key.value, out _);
            }
            if (shortTiles != null)
            {
                var key = new ChunkKey8
                {
                    x = unchecked((short)ToCoordinate(x)),
                    y = unchecked((short)ToCoordinate(y)),
                    z = unchecked((short)ToCoordinate(z))
                };
                return shortTiles.TryRemove(key.value, out _);
            }
            return wideTiles!.TryRemove((x, y, z), out _);
        }

        private static K FromByte(sbyte coordinate)
        {
            object value = typeof(K) == typeof(byte) ? (object)unchecked((byte)coordinate) : coordinate;
            return (K)Convert.ChangeType(value, typeof(K));
        }

        private static K FromShort(short coordinate)
        {
            object value;
            if (typeof(K) == typeof(ushort)) value = unchecked((ushort)coordinate);
            else if (typeof(K) == typeof(char)) value = unchecked((char)(ushort)coordinate);
            else value = coordinate;
            return (K)Convert.ChangeType(value, typeof(K));
        }

        /// <summary>Looks up an explicitly stored cell at any representable coordinate.</summary>
        public bool TryGet(int x, int y, int z, out T value)
        {
            if (TryGetStored(ToKey(x), ToKey(y), ToKey(z), out Cell cell))
            {
                value = cell.value;
                return true;
            }
            value = DefaultValue;
            return false;
        }

        /// <summary>Stores a non-default value at any representable coordinate, or removes a matching-default entry.</summary>
        /// <returns>True for a stored value or when an entry was removed.</returns>
        public bool TrySet(int x, int y, int z, T value)
        {
            K X = ToKey(x), Y = ToKey(y), Z = ToKey(z);
            if (Comparer.Equals(value, DefaultValue)) return RemoveStored(X, Y, Z);
            Store(X, Y, Z, new Cell(value));
            return true;
        }

        /// <summary>Enumerates stored entries, or all cells when includeDefault is true.</summary>
        /// <param name="includeDefault">True includes every cell; false yields dictionary entries only.</param>
        public IEnumerable<(int x, int y, int z, T value)> Enumerate(bool includeDefault = false)
        {
            if (includeDefault)
            {
                for (int x = 0; x < Size; x++)
                    for (int y = 0; y < Size; y++)
                        for (int z = 0; z < Size; z++)
                            yield return (x, y, z, this[x, y, z]);
                yield break;
            }
            if (byteTiles != null)
            {
                foreach (var kvp in byteTiles)
                {
                    var key = new ChunkKey4 { value = kvp.Key };
                    yield return (ToCoordinate(FromByte(key.x)), ToCoordinate(FromByte(key.y)),
                        ToCoordinate(FromByte(key.z)), kvp.Value.value);
                }
            }
            else if (shortTiles != null)
            {
                foreach (var kvp in shortTiles)
                {
                    var key = new ChunkKey8 { value = kvp.Key };
                    yield return (ToCoordinate(FromShort(key.x)), ToCoordinate(FromShort(key.y)),
                        ToCoordinate(FromShort(key.z)), kvp.Value.value);
                }
            }
            else
            {
                foreach (var kvp in wideTiles!)
                    yield return (ToCoordinate(kvp.Key.Item1), ToCoordinate(kvp.Key.Item2),
                        ToCoordinate(kvp.Key.Item3), kvp.Value.value);
            }
        }

        /// <summary>Yields this chunk's stored local cells, filtering in the inner iterator only when exact is true.</summary>
        public IEnumerable<IEnumerable<(int x, int y, int z, T value)>> EnumerateRange(Range3D range, bool exact)
        {
            yield return exact ? EnumerateRangeExact(range) : Enumerate();
        }

        private IEnumerable<(int x, int y, int z, T value)> EnumerateRangeExact(Range3D range)
        {
            foreach (var cell in Enumerate())
                if (range.Contains(cell.x, cell.y, cell.z)) yield return cell;
        }

        /// <summary>Optimizes against the most common cell value.</summary>
        public IChunk3D<T>? Optimize() => OptimizeImpl(false, default!);

        /// <summary>Optimizes against an explicit default, including null or default(T).</summary>
        public IChunk3D<T>? Optimize(T defaultValue) => OptimizeImpl(true, defaultValue);

        private IChunk3D<T>? OptimizeImpl(bool hasDefaultValue, T defaultValue)
        {
            int total = checked(Size * Size * Size);
            var frequency = new ValueCounter<T>(Comparer);
            int storedInBounds = 0;
            foreach (var cell in Enumerate())
            {
                if ((uint)cell.x >= (uint)Size || (uint)cell.y >= (uint)Size || (uint)cell.z >= (uint)Size) continue;
                storedInBounds++;
                frequency.Add(cell.value);
            }
            frequency.Add(DefaultValue, total - storedInBounds);
            T targetDefault = hasDefaultValue ? defaultValue : frequency.MostCommon(DefaultValue);
            int targetCount = frequency.Count(targetDefault);
            if (storedInBounds != StoredCount) return this;
            if (targetCount == total && (hasDefaultValue || Comparer.Equals(targetDefault, DefaultValue))) return null;
            if (total - targetCount >= StoredCount) return this;

            var replacement = new SparseChunk3D<K, T>(Size, targetDefault, Comparer, Serializer);
            replacement.userdata = userdata;
            for (int x = 0; x < Size; x++)
                for (int y = 0; y < Size; y++)
                    for (int z = 0; z < Size; z++)
                    {
                        T value = this[x, y, z];
                        if (!Comparer.Equals(value, targetDefault)) replacement[x, y, z] = value;
                    }
            return replacement;
        }

        /// <summary>Copies this chunk into a dense buffer of the same size.</summary>
        public DenseChunk3D<K, T> ToDenseChunk()
        {
            return ToDenseChunk(Size);
        }

        /// <summary>Copies this chunk into a dense buffer whose side length is at least Size.</summary>
        public DenseChunk3D<K, T> ToDenseChunk(int size)
        {
            if (size < Size) throw new ArgumentOutOfRangeException(nameof(size));
            var denseChunk = new DenseChunk3D<K, T>(size, DefaultValue, Comparer, Serializer);
            denseChunk.userdata = userdata;
            foreach (var cell in Enumerate())
                if ((uint)cell.x < (uint)size && (uint)cell.y < (uint)size && (uint)cell.z < (uint)size)
                    denseChunk[cell.x, cell.y, cell.z] = cell.value;
            return denseChunk;
        }

        /// <summary>Calls the optional whole-chunk serializer.</summary>
        public virtual byte[] Serialize() => Serializer?.Serialize(this)
            ?? throw new NotSupportedException("No serializer has been supplied for this chunk.");
    }
}
