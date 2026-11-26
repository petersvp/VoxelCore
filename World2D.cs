using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace PiDev.VoxelCore
{
    /// <summary>A lazily created grid of 2D chunks addressed by world coordinates.</summary>
    /// <remarks>Chunk coordinates are stored as signed 16-bit values and wrap outside that range. The chunk map supports concurrent access, but callers must coordinate simultaneous access to each chunk's cells and mutable world settings.</remarks>
    /// <example><![CDATA[
    /// var world = new World2D<byte, string>(_ => new SparseChunk2D<byte, string>(16, "empty"));
    /// world[-1, 3] = "stone";
    /// foreach (var entry in world.EnumerateChunks())
    /// {
    ///     IChunk2D<string> chunk = entry.Value;
    /// }
    /// ]]></example>
    public class World2D<K, T> : IVoxelDataAccess2D<T> where K : unmanaged
    {
        /// <summary>Records whether a default value was supplied to the constructor.</summary>
        public bool usePreferredDefaultValue;
        /// <summary>Value returned for missing chunks or outside bounds, and passed to chunk optimization.</summary>
        public T defaultValue;

        /// <summary>Loaded chunks keyed by packed signed 16-bit chunk coordinates.</summary>
        public readonly ConcurrentDictionary<int, IChunk2D<T>> chunks = new();

        /// <summary>Creates a chunk for the supplied inclusive world-space range.</summary>
        /// <remarks>Concurrent first access can call the factory more than once for the same coordinate; only one result is stored.</remarks>
        public delegate IChunk2D<T> ChunkFactoryDelegate(Range2D range);
        private readonly ChunkFactoryDelegate chunkFactory;
        private readonly int chunkSize;
        /// <summary>Side length of each square chunk.</summary>
        public int ChunkSize => chunkSize;

        /// <summary>Enumerates chunks already created by this world and their chunk-coordinate keys. Concurrent changes may appear during enumeration.</summary>
        public IEnumerable<KeyValuePair<(int x, int y), IChunk2D<T>>> EnumerateChunks()
        {
            foreach (var kv in chunks)
                yield return new KeyValuePair<(int x, int y), IChunk2D<T>>(UnpackChunkKey(kv.Key), kv.Value);
        }

        /// <summary>Enumerates loaded chunks whose nominal bounds intersect the inclusive world-space range.</summary>
        public IEnumerable<(int x, int y, IChunk2D<T> chunk)> GetChunksForRange(Range2D range)
        {
            if (range.minX > range.maxX || range.minY > range.maxY) yield break;
            var min = GetChunkCoords(range.minX, range.minY);
            var max = GetChunkCoords(range.maxX, range.maxY);
            foreach (var entry in chunks)
            {
                var key = UnpackChunkKey(entry.Key);
                if (key.x < min.chunkX || key.x > max.chunkX ||
                    key.y < min.chunkY || key.y > max.chunkY) continue;
                yield return (key.x, key.y, entry.Value);
            }
        }

        /// <summary>Yields independent world-coordinate sequences from loaded chunks intersecting the inclusive range.</summary>
        /// <remarks>Exact filtering runs inside each sequence; non-exact sequences may include cells outside range. Missing chunks are not created.</remarks>
        public IEnumerable<IEnumerable<(int x, int y, T value)>> EnumerateRange(Range2D range, bool exact)
        {
            if (range.minX > range.maxX || range.minY > range.maxY) yield break;
            var min = GetChunkCoords(range.minX, range.minY);
            var max = GetChunkCoords(range.maxX, range.maxY);
            foreach (var entry in chunks)
            {
                var key = UnpackChunkKey(entry.Key);
                if (key.x < min.chunkX || key.x > max.chunkX ||
                    key.y < min.chunkY || key.y > max.chunkY) continue;
                int x = key.x * chunkSize, y = key.y * chunkSize;
                yield return exact ? EnumerateChunkWorldExact(entry.Value, x, y, range)
                    : EnumerateChunkWorld(entry.Value, x, y);
            }
        }

        private static IEnumerable<(int x, int y, T value)> EnumerateChunkWorld(
            IChunk2D<T> chunk, int offsetX, int offsetY)
        {
            foreach (var cell in chunk.Enumerate())
                yield return (offsetX + cell.x, offsetY + cell.y, cell.value);
        }

        private static IEnumerable<(int x, int y, T value)> EnumerateChunkWorldExact(
            IChunk2D<T> chunk, int offsetX, int offsetY, Range2D range)
        {
            foreach (var cell in chunk.Enumerate())
            {
                int x = offsetX + cell.x, y = offsetY + cell.y;
                if (range.Contains(x, y)) yield return (x, y, cell.value);
            }
        }

        /// <summary>Optional inclusive bounds for tile reads and writes; null disables bounds checking.</summary>
        public Range2D? worldBounds;

        /// <summary>Creates a world that produces chunks when needed for writes or explicitly ensured.</summary>
        /// <param name="factory">Receives the new chunk's inclusive world-space range.</param>
        /// <param name="chunkSize">Side length used for coordinate mapping.</param>
        /// <remarks>default(T) is passed to chunk optimization unless the other constructor supplies a value.</remarks>
        public World2D(ChunkFactoryDelegate factory, int chunkSize = 16)
        {
            this.chunkFactory = factory;
            this.chunkSize = chunkSize;
            defaultValue = default!;
            usePreferredDefaultValue = false;
        }

        /// <summary>Creates a world with an explicit default value, including null or default(T).</summary>
        public World2D(ChunkFactoryDelegate factory, int chunkSize, T defaultValue)
        {
            this.chunkFactory = factory;
            this.chunkSize = chunkSize;
            this.defaultValue = defaultValue;
            usePreferredDefaultValue = true;
        }

        /// <summary>Returns an existing chunk by chunk coordinates, or null.</summary>
        public IChunk2D<T>? GetChunk(int chunkX, int chunkY) =>
            chunks.TryGetValue(PackChunkKey(chunkX, chunkY), out var chunk) ? chunk : null;

        /// <summary>Gets or creates a chunk by chunk coordinates.</summary>
        public IChunk2D<T> EnsureChunk(int chunkX, int chunkY)
        {
            int key = PackChunkKey(chunkX, chunkY);
            if (chunks.TryGetValue(key, out var chunk)) return chunk;
            return chunks.GetOrAdd(key, packed =>
            {
                var coordinate = UnpackChunkKey(packed);
                return chunkFactory(new Range2D(
                    coordinate.x * chunkSize, (coordinate.x + 1) * chunkSize - 1,
                    coordinate.y * chunkSize, (coordinate.y + 1) * chunkSize - 1));
            });
        }

        private static int PackChunkKey(int x, int y)
        {
            // World chunk coordinates are intentionally limited to signed 16-bit values.
            var key = new ChunkKey2DShort { x = unchecked((short)x), y = unchecked((short)y) };
            return key.value;
        }

        private static (int x, int y) UnpackChunkKey(int value)
        {
            var key = new ChunkKey2DShort { value = value };
            return (key.x, key.y);
        }

        private (int chunkX, int chunkY, int localX, int localY) GetChunkCoords(int worldX, int worldY)
        {
            int chunkX = worldX / chunkSize;
            int chunkY = worldY / chunkSize;
            int localX = worldX % chunkSize;
            int localY = worldY % chunkSize;

            if (localX < 0) { chunkX -= 1; localX += chunkSize; }
            if (localY < 0) { chunkY -= 1; localY += chunkSize; }
            return (chunkX, chunkY, localX, localY);
        }

        /// <summary>Reads or writes a world-space cell. A write creates its chunk if needed.</summary>
        public T this[int worldX, int worldY]
        {
            get => GetTile(worldX, worldY);
            set => SetTile(worldX, worldY, value);
        }

        /// <summary>Reads a cell, returning the world default for missing chunks or out-of-bounds points.</summary>
        public T GetTile(int worldX, int worldY)
        {
            if (worldBounds is Range2D bounds && !bounds.Contains((worldX, worldY))) return defaultValue;
            (int chunkX, int chunkY, int localX, int localY) = GetChunkCoords(worldX, worldY);
            var chunk = GetChunk(chunkX, chunkY);
            return chunk == null ? defaultValue : chunk[localX, localY];
        }

        /// <summary>Writes a cell, creating its chunk unless the point is outside enabled bounds.</summary>
        public void SetTile(int worldX, int worldY, T value)
        {
            if (worldBounds is Range2D bounds && !bounds.Contains((worldX, worldY))) return;
            (int chunkX, int chunkY, int localX, int localY) = GetChunkCoords(worldX, worldY);
            EnsureChunk(chunkX, chunkY)[localX, localY] = value;
        }

        /// <summary>Reads only an existing in-bounds chunk; returns false and the supplied fallback otherwise.</summary>
        public bool TryGetTile(int worldX, int worldY, out T value, T defaultValue)
        {
            if (worldBounds is Range2D bounds && !bounds.Contains((worldX, worldY))) { value = defaultValue; return false; }
            (int chunkX, int chunkY, int localX, int localY) = GetChunkCoords(worldX, worldY);
            var chunk = GetChunk(chunkX, chunkY);
            if (chunk == null)
            {
                value = defaultValue;
                return false;
            }
            value = chunk[localX, localY];
            return true;
        }

        /// <summary>Writes only to an existing in-bounds chunk; returns false if none exists.</summary>
        public bool TrySetTile(int worldX, int worldY, T value)
        {
            if (worldBounds is Range2D bounds && !bounds.Contains((worldX, worldY))) return false;
            (int chunkX, int chunkY, int localX, int localY) = GetChunkCoords(worldX, worldY);
            if (!chunks.TryGetValue(PackChunkKey(chunkX, chunkY), out var chunk))
                return false;

            chunk[localX, localY] = value;
            return true;
        }

        /// <summary>Inserts or replaces a chunk at chunk coordinates, or removes it when chunk is null.</summary>
        /// <remarks>Callers must coordinate access to an existing chunk while replacing it.</remarks>
        public void SetChunk(int chunkX, int chunkY, IChunk2D<T>? chunk)
        {
            if (chunk == null)
            {
                chunks.TryRemove(PackChunkKey(chunkX, chunkY), out _);
                return;
            }
            if (chunk.Size != chunkSize) throw new ArgumentException("Chunk size must match the world chunk size.", nameof(chunk));
            chunks[PackChunkKey(chunkX, chunkY)] = chunk;
        }

        /// <summary>Removes an existing chunk by chunk coordinates without creating one.</summary>
        public void RemoveChunk(int chunkX, int chunkY)
        {
            chunks.TryRemove(PackChunkKey(chunkX, chunkY), out _);
        }

        /// <summary>Optimizes an existing chunk against the world default and removes it when optimization returns null.</summary>
        public void OptimizeChunk(int chunkX, int chunkY)
        {
            int key = PackChunkKey(chunkX, chunkY);
            if (!chunks.TryGetValue(key, out var chunk)) return;
            IChunk2D<T>? optimized;
            if (chunk is DenseChunk2D<K, T> denseChunk)
                optimized = denseChunk.Optimize(defaultValue);
            else if (chunk is SparseChunk2D<K, T> sparseChunk)
                optimized = sparseChunk.Optimize(defaultValue);
            else return;

            if (optimized == null)
                ((ICollection<KeyValuePair<int, IChunk2D<T>>>)chunks).Remove(new(key, chunk));
            else if (!ReferenceEquals(optimized, chunk))
                chunks.TryUpdate(key, optimized, chunk);
        }

        /// <summary>Applies OptimizeChunk to a snapshot of all loaded chunk keys.</summary>
        public void OptimizeAllChunks()
        {
            var keys = new List<int>(chunks.Keys);
            foreach (int key in keys)
            {
                var coordinate = UnpackChunkKey(key);
                OptimizeChunk(coordinate.x, coordinate.y);
            }
        }

        /// <summary>Optimizes a snapshot of loaded chunk keys in parallel. Callers must coordinate access to each chunk and changes to world settings while it is being optimized.</summary>
        public void OptimizeAllChunksParallel()
        {
            Parallel.ForEach(chunks.Keys, key =>
            {
                var coordinate = UnpackChunkKey(key);
                OptimizeChunk(coordinate.x, coordinate.y);
            });
        }

    }
}
