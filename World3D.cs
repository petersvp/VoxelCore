using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace PiDev.VoxelCore
{
    /// <summary>A lazily created grid of 3D chunks addressed by world coordinates.</summary>
    /// <remarks>The chunk map supports concurrent access, but callers must coordinate simultaneous access to each chunk's cells and mutable world settings.</remarks>
    /// <example><![CDATA[
    /// var world = new World3D<sbyte, string>(_ => new SparseChunk3D<sbyte, string>(16, "empty"));
    /// world[-1, 0, 2] = "stone";
    /// world.OptimizeAllChunks();
    /// foreach (var entry in world.EnumerateChunks())
    /// {
    ///     IChunk3D<string> chunk = entry.Value;
    /// }
    /// ]]></example>
    public class World3D<K, T> : IVoxelDataAccess3D<T> where K : unmanaged
    {
        /// <summary>Value returned for missing chunks or outside bounds, and passed to chunk optimization.</summary>
        public T defaultValue;

        public readonly ConcurrentDictionary<(int, int, int), IChunk3D<T>> chunks = new();

        /// <summary>Creates a chunk for the supplied inclusive world-space range.</summary>
        /// <remarks>Concurrent first access can call the factory more than once for the same coordinate; only one result is stored.</remarks>
        public delegate IChunk3D<T> ChunkFactoryDelegate(Range3D range);
        private readonly ChunkFactoryDelegate chunkFactory;
        private readonly int chunkSize;
        /// <summary>Side length of each cubic chunk.</summary>
        public int ChunkSize => chunkSize;

        /// <summary>Enumerates chunks already created by this world and their chunk-coordinate keys. Concurrent changes may appear during enumeration.</summary>
        public IEnumerable<KeyValuePair<(int x, int y, int z), IChunk3D<T>>> EnumerateChunks()
        {
            foreach (var kv in chunks) yield return kv;
        }

        /// <summary>Enumerates loaded chunks whose nominal bounds intersect the inclusive world-space range.</summary>
        public IEnumerable<(int x, int y, int z, IChunk3D<T> chunk)> GetChunksForRange(Range3D range)
        {
            if (range.minX > range.maxX || range.minY > range.maxY || range.minZ > range.maxZ) yield break;
            var min = GetChunkCoords(range.minX, range.minY, range.minZ);
            var max = GetChunkCoords(range.maxX, range.maxY, range.maxZ);
            foreach (var entry in chunks)
            {
                var key = entry.Key;
                if (key.Item1 < min.chunkX || key.Item1 > max.chunkX ||
                    key.Item2 < min.chunkY || key.Item2 > max.chunkY ||
                    key.Item3 < min.chunkZ || key.Item3 > max.chunkZ) continue;
                yield return (key.Item1, key.Item2, key.Item3, entry.Value);
            }
        }

        /// <summary>Yields independent world-coordinate sequences from loaded chunks intersecting the inclusive range.</summary>
        /// <remarks>Exact filtering runs inside each sequence; non-exact sequences may include cells outside range. Missing chunks are not created.</remarks>
        public IEnumerable<IEnumerable<(int x, int y, int z, T value)>> EnumerateRange(Range3D range, bool exact)
        {
            if (range.minX > range.maxX || range.minY > range.maxY || range.minZ > range.maxZ) yield break;
            var min = GetChunkCoords(range.minX, range.minY, range.minZ);
            var max = GetChunkCoords(range.maxX, range.maxY, range.maxZ);
            foreach (var entry in chunks)
            {
                var key = entry.Key;
                if (key.Item1 < min.chunkX || key.Item1 > max.chunkX ||
                    key.Item2 < min.chunkY || key.Item2 > max.chunkY ||
                    key.Item3 < min.chunkZ || key.Item3 > max.chunkZ) continue;
                int x = key.Item1 * chunkSize, y = key.Item2 * chunkSize, z = key.Item3 * chunkSize;
                yield return exact ? EnumerateChunkWorldExact(entry.Value, x, y, z, range)
                    : EnumerateChunkWorld(entry.Value, x, y, z);
            }
        }

        private static IEnumerable<(int x, int y, int z, T value)> EnumerateChunkWorld(
            IChunk3D<T> chunk, int offsetX, int offsetY, int offsetZ)
        {
            foreach (var cell in chunk.Enumerate())
                yield return (offsetX + cell.x, offsetY + cell.y, offsetZ + cell.z, cell.value);
        }

        private static IEnumerable<(int x, int y, int z, T value)> EnumerateChunkWorldExact(
            IChunk3D<T> chunk, int offsetX, int offsetY, int offsetZ, Range3D range)
        {
            foreach (var cell in chunk.Enumerate())
            {
                int x = offsetX + cell.x, y = offsetY + cell.y, z = offsetZ + cell.z;
                if (range.Contains(x, y, z)) yield return (x, y, z, cell.value);
            }
        }

        /// <summary>Optional inclusive bounds for tile reads and writes; null disables bounds checking.</summary>
        public Range3D? worldBounds;

        /// <summary>Creates a world that produces chunks when needed for writes or explicitly ensured.</summary>
        /// <param name="factory">Receives the new chunk's inclusive world-space range.</param>
        /// <param name="chunkSize">Side length used for coordinate mapping.</param>
        public World3D(ChunkFactoryDelegate factory, int chunkSize = 16)
        {
            this.chunkFactory = factory;
            this.chunkSize = chunkSize;
            defaultValue = default!;
        }

        /// <summary>Creates a world with an explicit default value, including null or default(T).</summary>
        public World3D(ChunkFactoryDelegate factory, int chunkSize, T defaultValue)
        {
            this.chunkFactory = factory;
            this.chunkSize = chunkSize;
            this.defaultValue = defaultValue;
        }

        /// <summary>Returns an existing chunk by chunk coordinates, or null.</summary>
        public IChunk3D<T>? GetChunk(int chunkX, int chunkY, int chunkZ) =>
            chunks.TryGetValue((chunkX, chunkY, chunkZ), out var chunk) ? chunk : null;

        /// <summary>Gets or creates a chunk by chunk coordinates.</summary>
        public IChunk3D<T> EnsureChunk(int chunkX, int chunkY, int chunkZ)
        {
            var key = (chunkX, chunkY, chunkZ);
            if (chunks.TryGetValue(key, out var chunk)) return chunk;
            return chunks.GetOrAdd(key, coordinate => chunkFactory(new Range3D(
                coordinate.Item1 * chunkSize, (coordinate.Item1 + 1) * chunkSize - 1,
                coordinate.Item2 * chunkSize, (coordinate.Item2 + 1) * chunkSize - 1,
                coordinate.Item3 * chunkSize, (coordinate.Item3 + 1) * chunkSize - 1)));
        }

        private (int chunkX, int chunkY, int chunkZ, int localX, int localY, int localZ) GetChunkCoords(int worldX, int worldY, int worldZ)
        {
            int chunkX = worldX / chunkSize;
            int chunkY = worldY / chunkSize;
            int chunkZ = worldZ / chunkSize;
            int localX = worldX % chunkSize;
            int localY = worldY % chunkSize;
            int localZ = worldZ % chunkSize;

            if (localX < 0) { chunkX -= 1; localX += chunkSize; }
            if (localY < 0) { chunkY -= 1; localY += chunkSize; }
            if (localZ < 0) { chunkZ -= 1; localZ += chunkSize; }

            return (chunkX, chunkY, chunkZ, localX, localY, localZ);
        }

        /// <summary>Reads or writes a world-space cell. A write creates its chunk if needed.</summary>
        public T this[int worldX, int worldY, int worldZ]
        {
            get => GetTile(worldX, worldY, worldZ);
            set => SetTile(worldX, worldY, worldZ, value);
        }

        /// <summary>Reads a cell, returning the world default for missing chunks or out-of-bounds points.</summary>
        public T GetTile(int worldX, int worldY, int worldZ)
        {
            if (worldBounds is Range3D bounds && !bounds.Contains((worldX, worldY, worldZ))) return defaultValue;
            (int chunkX, int chunkY, int chunkZ, int localX, int localY, int localZ) = GetChunkCoords(worldX, worldY, worldZ);
            var chunk = GetChunk(chunkX, chunkY, chunkZ);
            return chunk == null ? defaultValue : chunk[localX, localY, localZ];
        }

        /// <summary>Writes a cell, creating its chunk unless the point is outside enabled bounds.</summary>
        public void SetTile(int worldX, int worldY, int worldZ, T value)
        {
            if (worldBounds is Range3D bounds && !bounds.Contains((worldX, worldY, worldZ))) return;
            (int chunkX, int chunkY, int chunkZ, int localX, int localY, int localZ) = GetChunkCoords(worldX, worldY, worldZ);
            EnsureChunk(chunkX, chunkY, chunkZ)[localX, localY, localZ] = value;
        }

        /// <summary>Reads only an existing in-bounds chunk; returns false and the supplied fallback otherwise.</summary>
        public bool TryGetTile(int worldX, int worldY, int worldZ, out T value, T defaultValue)
        {
            if (worldBounds is Range3D bounds && !bounds.Contains((worldX, worldY, worldZ))) { value = defaultValue; return false; }
            (int chunkX, int chunkY, int chunkZ, int localX, int localY, int localZ) = GetChunkCoords(worldX, worldY, worldZ);
            var chunk = GetChunk(chunkX, chunkY, chunkZ);
            if (chunk == null)
            {
                value = defaultValue;
                return false;
            }
            value = chunk[localX, localY, localZ];
            return true;
        }

        /// <summary>Writes only to an existing in-bounds chunk; returns false if none exists.</summary>
        public bool TrySetTile(int worldX, int worldY, int worldZ, T value)
        {
            if (worldBounds is Range3D bounds && !bounds.Contains((worldX, worldY, worldZ))) return false;
            (int chunkX, int chunkY, int chunkZ, int localX, int localY, int localZ) = GetChunkCoords(worldX, worldY, worldZ);
            if (!chunks.TryGetValue((chunkX, chunkY, chunkZ), out var chunk)) return false;
            chunk[localX, localY, localZ] = value;
            return true;
        }

        /// <summary>Inserts or replaces a chunk at chunk coordinates, or removes it when chunk is null.</summary>
        /// <remarks>Callers must coordinate access to an existing chunk while replacing it.</remarks>
        public void SetChunk(int chunkX, int chunkY, int chunkZ, IChunk3D<T>? chunk)
        {
            if (chunk == null)
            {
                chunks.TryRemove((chunkX, chunkY, chunkZ), out _);
                return;
            }
            if (chunk.Size != chunkSize) throw new ArgumentException("Chunk size must match the world chunk size.", nameof(chunk));
            chunks[(chunkX, chunkY, chunkZ)] = chunk;
        }

        /// <summary>Removes an existing chunk by chunk coordinates without creating one.</summary>
        public void RemoveChunk(int chunkX, int chunkY, int chunkZ)
        {
            chunks.TryRemove((chunkX, chunkY, chunkZ), out _);
        }

        /// <summary>Optimizes an existing chunk against the world default and removes it when optimization returns null.</summary>
        public void OptimizeChunk(int chunkX, int chunkY, int chunkZ)
        {
            var key = (chunkX, chunkY, chunkZ);
            if (!chunks.TryGetValue(key, out var chunk)) return;
            IChunk3D<T>? optimized;
            if (chunk is DenseChunk3D<K, T> denseChunk)
                optimized = denseChunk.Optimize(defaultValue);
            else if (chunk is SparseChunk3D<K, T> sparseChunk)
                optimized = sparseChunk.Optimize(defaultValue);
            else return;

            if (optimized == null)
                ((ICollection<KeyValuePair<(int, int, int), IChunk3D<T>>>)chunks).Remove(new(key, chunk));
            else if (!ReferenceEquals(optimized, chunk))
                chunks.TryUpdate(key, optimized, chunk);
        }

        /// <summary>Applies OptimizeChunk to a snapshot of all loaded chunk keys.</summary>
        public void OptimizeAllChunks()
        {
            var keys = new List<(int, int, int)>(chunks.Keys);
            foreach (var key in keys) OptimizeChunk(key.Item1, key.Item2, key.Item3);
        }

        /// <summary>Optimizes a snapshot of loaded chunk keys in parallel. Callers must coordinate access to each chunk and changes to world settings while it is being optimized.</summary>
        public void OptimizeAllChunksParallel()
        {
            Parallel.ForEach(chunks.Keys, key => OptimizeChunk(key.Item1, key.Item2, key.Item3));
        }

    }
}
