using System.Globalization;
using System.Text;
using MVoxelEngine1.Graphics.Terrain;
using MVoxelEngine1.Graphics.Textures;
using MVoxelEngine1.Infrastructure.Loaders;
using MVoxelEngine1.Infrastructure.Managers;
using MVoxelEngine1.WorldGeneration.Native;

namespace MVoxelEngine1.Tests;

public sealed class WorldRepeatProbeTests
{
    private static string Out(string name) => Path.Combine(Environment.GetEnvironmentVariable("PROBE_OUT")!, name);

    private static void Log(string file, string line) => File.AppendAllText(Out(file), line + Environment.NewLine);

    private static float[] Map(long seed, int baseX, int baseZ, int sizeX, int sizeZ)
    {
        var noise = new NativeOpenSimplexNoiseState(new byte[NativeOpenSimplexNoiseState.StateByteCount]);
        noise.Initialize(seed);
        var heights = new float[sizeX * sizeZ];
        NativeHeightMap.FillHeightMap(noise.Permutation, noise.Permutation2D, baseX, baseZ, sizeX, sizeZ, heights);
        return heights;
    }

    [Fact(Explicit = true)]
    public void HeightMapShifts()
    {
        const int size = 1920;
        foreach (long seed in new long[] { 123456, 1, -5, 987654321 })
        {
            float[] origin = Map(seed, 0, 0, size, size);
            foreach ((string name, int dx, int dz) in new[] { ("repeat", 256000, -256000), ("control", 128000, -128000), ("oblique", 349700, 93700) })
            {
                float[] other = Map(seed, dx, dz, size, size);
                int equalInt = 0, maxInt = 0, bitEqual = 0;
                float maxFloat = 0;
                for (int i = 0; i < origin.Length; i++)
                {
                    int difference = Math.Abs((int)origin[i] - (int)other[i]);
                    if (difference == 0) equalInt++;
                    maxInt = Math.Max(maxInt, difference);
                    maxFloat = Math.Max(maxFloat, Math.Abs(origin[i] - other[i]));
                    if (BitConverter.SingleToInt32Bits(origin[i]) == BitConverter.SingleToInt32Bits(other[i])) bitEqual++;
                }

                Log("a1.txt", string.Create(CultureInfo.InvariantCulture, $"seed={seed} {name} shift=({dx},{dz}) blocks={origin.Length} equalIntHeight={equalInt} maxIntDiff={maxInt} maxFloatDiff={maxFloat} bitEqualFloat={bitEqual} originMin={origin.Min()} originMax={origin.Max()}"));
            }
        }
    }

    [Fact(Explicit = true)]
    public void Picture()
    {
        const int size = 1920, step = 3, side = size / step, gap = 8;
        float[][] maps = [Map(123456, 0, 0, size, size), Map(123456, 256000, -256000, size, size), Map(123456, 128000, -128000, size, size)];
        float min = maps.Min(static m => m.Min()), max = maps.Max(static m => m.Max());
        int width = side * 3 + gap * 2;
        var pixels = new byte[width * side];
        Array.Fill(pixels, (byte)255);
        for (int m = 0; m < 3; m++)
            for (int row = 0; row < side; row++)
                for (int col = 0; col < side; col++)
                    // image columns are world X, image rows are world Z
                    pixels[row * width + m * (side + gap) + col] = (byte)(254f * (maps[m][col * step * size + row * step] - min) / (max - min));
        using FileStream stream = File.Create(Out("heights.pgm"));
        stream.Write(Encoding.ASCII.GetBytes($"P5\n{width} {side}\n255\n"));
        stream.Write(pixels);
        Log("a4.txt", string.Create(CultureInfo.InvariantCulture, $"grey range min={min} max={max} step={step} panels=origin|(256000,-256000)|(128000,-128000)"));
    }

    [Fact(Explicit = true)]
    public void FloatPrecision()
    {
        const float scale = 0.001f;
        foreach (int distance in new[] { 0, 256000, 1_000_000, 10_000_000, 100_000_000, 1_000_000_000 })
        {
            float[] h = Map(123456, distance, 0, 160, 1);
            int sameFloat = 0, sameInt = 0, sameCoordinate = 0, maxStep = 0;
            for (int i = 0; i + 1 < 160; i++)
            {
                if (BitConverter.SingleToInt32Bits(h[i]) == BitConverter.SingleToInt32Bits(h[i + 1])) sameFloat++;
                if ((int)h[i] == (int)h[i + 1]) sameInt++;
                maxStep = Math.Max(maxStep, Math.Abs((int)h[i] - (int)h[i + 1]));
                float a = (distance + i) * scale, b = (distance + i + 1) * scale;
                if (a == b) sameCoordinate++;
            }

            Log("a5.txt", $"distance={distance} neighbourPairs=159 sameNoiseCoordinate={sameCoordinate} sameFloatHeight={sameFloat} sameIntHeight={sameInt} maxIntStep={maxStep} distinctFloatHeights={h.Distinct().Count()}");
        }

        for (int x = 0; x < int.MaxValue - 1; x++)
        {
            float a = x * scale, b = (x + 1) * scale;
            if (a == b)
            {
                Log("a5.txt", $"first x with the same noise coordinate as x+1: {x}");
                break;
            }
        }
    }

    [Fact(Explicit = true)]
    public void HeadlessWorldColumns()
    {
        using TestWorkspace workspace = TestPaths.CreateWorkspace();
        Log("a2.txt", "gameData=" + workspace.GameDataRoot);
        GameManager.Initialize(workspace.GameDataRoot);
        GameManager.LoadGameDefaultSettings(GameManager.SelectGameFolder("Default"));
        TerrainLoader.allBlockTypes.Clear();
        TerrainLoader.allBlockTypesByBaseType.Clear();
        TerrainLoader.allBlockTypesByIds.Clear();
        TerrainLoader.allBlockTypeObjects.Clear();
        _ = new TerrainLoader();
        BiomeManager.LoadAllBiomes();
        FlagManager.flags.seed = 123456;
        FlagManager.flags.worldName = "T";
        foreach (var block in TerrainLoader.allBlockTypeObjects)
            Log("a2.txt", $"block id={block.ID} name={block.Name}");
        var atlas = new BlockTextureAtlas(BlockTextureAtlasUploadMode.SimulatedGpuUpload);
        ChunkRender.terrainTextureAtlas = atlas;
        using NativeWorld world = NativeWorld.CreateHeadless(atlas);

        const int perSide = 50, spacing = 75, first = -1837, height = 1120;
        ushort[] Read(int shiftX, int shiftZ)
        {
            var data = new ushort[perSide * perSide * height];
            for (int i = 0; i < perSide; i++)
                for (int k = 0; k < perSide; k++)
                    for (int y = 0; y < height; y++)
                        data[(i * perSide + k) * height + y] = world.GetBlock(shiftX + first + i * spacing, y, shiftZ + first + k * spacing);
            return data;
        }

        ushort[] near = Read(0, 0);
        foreach ((string name, int cx, int cz) in new[] { ("repeat", 1600, -1600), ("control", 800, -800) })
        {
            world.PlayerChunkPosition = (cx, 0, cz);
            ushort[] far = Read(cx * 160, cz * 160);
            int differingBlocks = 0, solidVersusAir = 0, material = 0, differingColumns = 0, topDifferent = 0, maxTop = 0;
            var pairs = new SortedDictionary<(ushort, ushort), int>();
            for (int c = 0; c < perSide * perSide; c++)
            {
                int topNear = -1, topFar = -1, inColumn = 0;
                for (int y = 0; y < height; y++)
                {
                    ushort a = near[c * height + y], b = far[c * height + y];
                    if (a != 0) topNear = y;
                    if (b != 0) topFar = y;
                    if (a == b) continue;
                    inColumn++;
                    if (a == 0 || b == 0) solidVersusAir++; else material++;
                    pairs[(a, b)] = pairs.GetValueOrDefault((a, b)) + 1;
                }

                differingBlocks += inColumn;
                if (inColumn != 0) differingColumns++;
                if (topNear != topFar) topDifferent++;
                maxTop = Math.Max(maxTop, Math.Abs(topNear - topFar));
            }

            // the engine's own analytic surface height for the same columns, without the soil noise
            int heightEqual = 0, heightMax = 0;
            for (int i = 0; i < perSide; i++)
                for (int k = 0; k < perSide; k++)
                {
                    int a = (int)Map(123456, first + i * spacing, first + k * spacing, 1, 1)[0];
                    int b = (int)Map(123456, cx * 160 + first + i * spacing, cz * 160 + first + k * spacing, 1, 1)[0];
                    if (a == b) heightEqual++;
                    heightMax = Math.Max(heightMax, Math.Abs(a - b));
                }

            Log("a2.txt", $"{name} chunkShift=({cx},{cz}) columns={perSide * perSide} blocksPerColumn={height} blocks={near.Length} nonAirNear={near.Count(static v => v != 0)} differingBlocks={differingBlocks} solidVsAir={solidVersusAir} materialOnly={material} differingColumns={differingColumns} columnsWithDifferentTopBlock={topDifferent} maxTopDiff={maxTop} noiseHeightEqualColumns={heightEqual} noiseHeightMaxDiff={heightMax}");
            foreach (var pair in pairs)
                Log("a2.txt", $"  near={pair.Key.Item1} far={pair.Key.Item2} count={pair.Value}");
        }
    }
}
