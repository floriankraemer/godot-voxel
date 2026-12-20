# Streaming

## Generator

`IVoxelGenerator` (in `Core/Streaming`, engine-independent) is the game-supplied terrain source for streaming worlds.

```csharp
public interface IVoxelGenerator
{
    void Generate(Int3 chunk, int lod, Span<byte> dst);
    bool TryGetUniform(Int3 chunk, int lod, out byte id) { id = 0; return false; } // default: never uniform
}
```

**Contract**

- `dst` holds 32768 ids, index `x | y << 5 | z << 10` (same as a `VoxelVolume` chunk). Negative chunk coordinates are valid.
- At LOD `L` the cell size is `s = 2^L` voxels. Cell `(x,y,z)` of chunk `c` covers world voxels `c*32*s + (x,y,z)*s` to `+s-1`.
- **Sample point:** each cell is the world function sampled at one point, not an average: the cell's min corner for `L = 0`, the min corner `+ s/2` (cell centre) for `L > 0`. A coarse cell therefore equals the fine voxel at its sample point, and coarse and fine terrain agree there.
- **Threading:** called concurrently from worker threads. Implementations must be pure and deterministic for `(chunk, lod)`, with no shared mutable state.
- `TryGetUniform` is a fast skip for sky or deep rock. It must never return true when `Generate` would produce anything else; returning false for a uniform chunk is fine.

**Sample generator: `HeightmapGenerator`**

Immutable and thread-safe. Surface height `S(x,z) = floor(BaseHeight + (2*fbm - 1) * Amplitude)` from 2D fractal value noise (lacunarity 2, gain 0.5). Layers: `y < BedrockLayers` bedrock, `y > S` air, `y == S` grass, next `DirtDepth` voxels dirt, stone below.

| Property | Default | Meaning |
|---|---|---|
| `Seed` | 1337 | noise seed |
| `BaseHeight` | 64 | mean surface, voxels |
| `Amplitude` | 48 | surface within ± this |
| `Octaves` | 5 | fBm octaves (1..16) |
| `Frequency` | 1/256 | cycles per voxel |
| `BedrockLayers` / `DirtDepth` | 2 / 3 | layer thickness |
| `Bedrock`/`Stone`/`Dirt`/`Grass` | 1/2/3/4 | palette ids |

Heights for a chunk's 32×32 columns are computed once, 8 columns at a time with `Vector256<float>` (scalar fallback, bit-identical results), then rows are filled with span fills. `TryGetUniform` uses the conservative bound `BaseHeight ± Amplitude` to answer all-air, all-stone and all-bedrock chunks.
