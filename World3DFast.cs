using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace PiDev.VoxelCore
{

    /// <summary>A lazily created grid of 3D chunks addressed by world coordinates.</summary>
    /// <remarks>The chunk map supports concurrent access, but callers must coordinate simultaneous access to each chunk's cells and mutable world settings.</remarks>
    /// <example><![CDATA[
    /// var world = new World3DFast<sbyte, bool>(_ => new SparseChunk3DFast<sbyte, bool>(16, false));
    /// world[-1, 0, 2] = true;
    /// world.OptimizeAllChunks();
    /// foreach (var entry in world.EnumerateChunks())
    /// {
    ///     byte[] data = world.GetSerializer(null).SerializeOptimal(entry.Value, true);
    /// }
    /// ]]></example>
    public class World3DFast<K, T> : IVoxelDataAccess3D<T> where T : unmanaged where K : unmanaged
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long PackChunkKey(int x, int y, int z)
        {
            var key = new ChunkKey8 { x = unchecked((short)x), y = unchecked((short)y), z = unchecked((short)z) };
            return key.value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static (int x, int y, int z) UnpackChunkKey(long value)
        {
            var key = new ChunkKey8 { value = value };
            return (key.x, key.y, key.z);
        }

        /// <summary>Value returned for missing chunks or outside bounds, and passed to chunk optimization.</summary>
        public T defaultValue;

        public readonly ConcurrentDictionary<long, IChunk3DFast<T>> chunks = new();
        public ConcurrentDictionary<long, IChunk3DFast<T>> Chunks => chunks;

        /// <summary>Creates a chunk for the supplied inclusive world-space range.</summary>
        /// <remarks>Concurrent first access can call the factory more than once for the same coordinate; only one result is stored.</remarks>
        public delegate IChunk3DFast<T> ChunkFactoryDelegate(Range3D range);
        private readonly ChunkFactoryDelegate chunkFactory;
        private readonly int chunkSize;
        /// <summary>Side length of each cubic chunk.</summary>
        public int ChunkSize => chunkSize;

        /// <summary>Enumerates chunks already created by this world and their chunk-coordinate keys. Concurrent changes may appear during enumeration.</summary>
        public IEnumerable<KeyValuePair<(int x, int y, int z), IChunk3DFast<T>>> EnumerateChunks()
        {
            foreach (var kv in chunks)
                yield return new KeyValuePair<(int x, int y, int z), IChunk3DFast<T>>(UnpackChunkKey(kv.Key), kv.Value);
        }

        /// <summary>Enumerates loaded chunks whose nominal bounds intersect the inclusive world-space range.</summary>
        public IEnumerable<(int x, int y, int z, IChunk3DFast<T> chunk)> GetChunksForRange(Range3D range)
        {
            if (range.minX > range.maxX || range.minY > range.maxY || range.minZ > range.maxZ) yield break;
            var min = GetChunkCoords(range.minX, range.minY, range.minZ);
            var max = GetChunkCoords(range.maxX, range.maxY, range.maxZ);
            foreach (var entry in chunks)
            {
                var key = UnpackChunkKey(entry.Key);
                if (key.x < min.chunkX || key.x > max.chunkX ||
                    key.y < min.chunkY || key.y > max.chunkY ||
                    key.z < min.chunkZ || key.z > max.chunkZ) continue;
                yield return (key.x, key.y, key.z, entry.Value);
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
                var key = UnpackChunkKey(entry.Key);
                if (key.x < min.chunkX || key.x > max.chunkX ||
                    key.y < min.chunkY || key.y > max.chunkY ||
                    key.z < min.chunkZ || key.z > max.chunkZ) continue;
                int x = key.x * chunkSize, y = key.y * chunkSize, z = key.z * chunkSize;
                yield return exact ? EnumerateChunkWorldExact(entry.Value, x, y, z, range)
                    : EnumerateChunkWorld(entry.Value, x, y, z);
            }
        }

        private static IEnumerable<(int x, int y, int z, T value)> EnumerateChunkWorld(
            IChunk3DFast<T> chunk, int offsetX, int offsetY, int offsetZ)
        {
            foreach (var cell in chunk.Enumerate())
                yield return (offsetX + cell.x, offsetY + cell.y, offsetZ + cell.z, cell.value);
        }

        private static IEnumerable<(int x, int y, int z, T value)> EnumerateChunkWorldExact(
            IChunk3DFast<T> chunk, int offsetX, int offsetY, int offsetZ, Range3D range)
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
        public World3DFast(ChunkFactoryDelegate factory, int chunkSize = 16)
        {
            this.chunkFactory = factory;
            this.chunkSize = chunkSize;
        }

        /// <summary>Returns an existing chunk by chunk coordinates, or null.</summary>
        public IChunk3DFast<T>? GetChunk(int chunkX, int chunkY, int chunkZ) =>
            chunks.TryGetValue(PackChunkKey(chunkX, chunkY, chunkZ), out var chunk) ? chunk : null;

        /// <summary>Gets or creates a chunk by chunk coordinates.</summary>
        public IChunk3DFast<T> EnsureChunk(int chunkX, int chunkY, int chunkZ)
        {
            long key = PackChunkKey(chunkX, chunkY, chunkZ);
            if (chunks.TryGetValue(key, out var chunk)) return chunk;
            return chunks.GetOrAdd(key, packed =>
            {
                var coordinate = UnpackChunkKey(packed);
                return chunkFactory(new Range3D(
                    coordinate.x * chunkSize, (coordinate.x + 1) * chunkSize - 1,
                    coordinate.y * chunkSize, (coordinate.y + 1) * chunkSize - 1,
                    coordinate.z * chunkSize, (coordinate.z + 1) * chunkSize - 1));
            });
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
            if (!chunks.TryGetValue(PackChunkKey(chunkX, chunkY, chunkZ), out var chunk)) return false;
            chunk[localX, localY, localZ] = value;
            return true;
        }

        /// <summary>Inserts or replaces a chunk at chunk coordinates, or removes it when chunk is null.</summary>
        /// <remarks>Callers must coordinate access to an existing chunk while replacing it.</remarks>
        public void SetChunk(int chunkX, int chunkY, int chunkZ, IChunk3DFast<T>? chunk)
        {
            if (chunk == null)
            {
                chunks.TryRemove(PackChunkKey(chunkX, chunkY, chunkZ), out _);
                return;
            }
            if (chunk.Size != chunkSize) throw new ArgumentException("Chunk size must match the world chunk size.", nameof(chunk));
            chunks[PackChunkKey(chunkX, chunkY, chunkZ)] = chunk;
        }

        /// <summary>Removes an existing chunk by chunk coordinates without creating one.</summary>
        public void RemoveChunk(int chunkX, int chunkY, int chunkZ)
        {
            chunks.TryRemove(PackChunkKey(chunkX, chunkY, chunkZ), out _);
        }

        /// <summary>Optimizes an existing chunk against the world default and removes it when optimization returns null.</summary>
        public void OptimizeChunk(int chunkX, int chunkY, int chunkZ)
        {
            long key = PackChunkKey(chunkX, chunkY, chunkZ);
            if (!chunks.TryGetValue(key, out var chunk)) return;
            IChunk3DFast<T>? optimized;
            if (chunk is DenseChunk3DFast<K, T> denseChunk)
                optimized = denseChunk.Optimize(defaultValue);
            else if (chunk is SparseChunk3DFast<K, T> sparseChunk)
                optimized = sparseChunk.Optimize(defaultValue);
            else return;

            if (optimized == null)
                ((ICollection<KeyValuePair<long, IChunk3DFast<T>>>)chunks).Remove(new(key, chunk));
            else if (!ReferenceEquals(optimized, chunk))
                chunks.TryUpdate(key, optimized, chunk);
        }

        /// <summary>Applies OptimizeChunk to a snapshot of all loaded chunk keys.</summary>
        public void OptimizeAllChunks()
        {
            var keys = new List<long>(chunks.Keys);
            foreach (var packed in keys)
            {
                var key = UnpackChunkKey(packed);
                OptimizeChunk(key.x, key.y, key.z);
            }
        }

        /// <summary>Optimizes a snapshot of loaded chunk keys in parallel. Callers must coordinate access to each chunk and changes to world settings while it is being optimized.</summary>
        public void OptimizeAllChunksParallel()
        {
            Parallel.ForEach(chunks.Keys, packed =>
            {
                var key = UnpackChunkKey(packed);
                OptimizeChunk(key.x, key.y, key.z);
            });
        }

        /// <summary>Creates a serializer with optional value replacements.</summary>
        public ChunkSerializer3D<K, T> GetSerializer(Dictionary<T, T>? replacements = null)
        {
            return new ChunkSerializer3D<K, T>(replacements);
        }

        /// <summary>Creates a direct serializer for concrete dense or sparse chunks without replacements.</summary>
        public ChunkBlitSerializer3D<K, T> GetFastSerializer()
        {
            return new ChunkBlitSerializer3D<K, T>();
        }
    }

}
