using MVoxelEngine1.Infrastructure.Resources;
using System.Diagnostics.CodeAnalysis;
using MVoxelEngine1.Infrastructure.Managers;

namespace MVoxelEngine1.Infrastructure.Loaders
{
    public class WorldLoader
    {
        public const string SavedQuadsDirectoryName = "quads";
        public const string SavedQuadFilePattern = "quad*x*.bin";

        public Guid ID { get; set; }
        public Guid RegionID { get; set; }
        public string worldName { get; set; } = string.Empty;
        public int seed { get; set; }
        public string currentWorldSaveDirectory { get; set; } = string.Empty;
        public string currentWorldDataFile { get; set; } = "world.txt";
        public string currentWorldSavedChunksSubDirectory { get; set; } = "chunks";

        private readonly Dictionary<Guid, string> worldSaves = new();
        private readonly List<WorldSaveData> detectedSaves = new();
        private readonly Action<string, string> publishWorldFile;

        public IReadOnlyDictionary<Guid, string> WorldSaves => worldSaves;

        public WorldLoader()
            : this(static (temporaryPath, finalPath) => File.Move(temporaryPath, finalPath, overwrite: true))
        {
        }

        internal WorldLoader(Action<string, string> publishWorldFile)
        {
            this.publishWorldFile = publishWorldFile;
        }

        public void ChooseWorld(string? requestedWorldName = null, int? requestedSeed = null)
        {
            if (requestedSeed.HasValue)
            {
                string resolvedWorldName = string.IsNullOrWhiteSpace(requestedWorldName)
                    ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"World{requestedSeed.Value}")
                    : requestedWorldName;
                LoadOrCreateWorldSave(resolvedWorldName, requestedSeed.Value);
                return;
            }

            DetectWorldSaves();

            if (worldSaves.Count == 0)
            {
                GenerateWorldSave();
                return;
            }

            Console.WriteLine(EngineMessages.SelectWorld);
            Console.WriteLine(EngineMessages.GenerateNewWorld);

            for (int index = 0; index < detectedSaves.Count; index++)
                Console.WriteLine($"{index + 1}. {detectedSaves[index].Name}, seed: {detectedSaves[index].Seed}");

            string? input = Console.ReadLine();
            if (!int.TryParse(input, out int selectedWorldIndex))
                throw new InvalidOperationException("World selection is not a valid number.");

            if (selectedWorldIndex == 0)
            {
                GenerateWorldSave();
                return;
            }

            if (selectedWorldIndex < 1 || selectedWorldIndex > detectedSaves.Count)
                throw new InvalidOperationException("World selection is outside the valid range.");

            LoadWorldSave(detectedSaves[selectedWorldIndex - 1].ID);
        }

        private void LoadOrCreateWorldSave(string name, int worldSeed)
        {
            DetectWorldSaves();
            WorldSaveData[] matches = detectedSaves
                .Where(save => save.Seed == worldSeed && string.Equals(save.Name, name, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matches.Length == 0)
            {
                CreateWorldSave(name, worldSeed);
                return;
            }

            // world.txt is written only at creation, so saved blocks decide before it does.
            var ranked = matches
                .Select(save => (save.ID, BlocksWritten: GetSavedBlocksWriteTimeUtc(save), Created: File.GetLastWriteTimeUtc(Path.Combine(GameManager.settings.savesWorldDirectory, save.ID.ToString(), currentWorldDataFile))))
                .OrderByDescending(save => save.BlocksWritten)
                .ThenByDescending(save => save.Created)
                .ToArray();
            if (ranked.Length > 1)
            {
                string reason = ranked[0].BlocksWritten == DateTime.MinValue
                    ? "none has saved blocks and it was created last"
                    : ranked[0].BlocksWritten == ranked[1].BlocksWritten
                        ? "it was created last among those whose saved blocks were written last"
                        : "its saved blocks were written last";
                Console.WriteLine($"{ranked.Length} saves are named {name} with seed {worldSeed}; loading id: {ranked[0].ID}, because {reason}");
            }

            LoadWorldSave(ranked[0].ID);
        }

        private static DateTime GetSavedBlocksWriteTimeUtc(WorldSaveData save)
        {
            string quadsDirectory = Path.Combine(GameManager.settings.savesWorldDirectory, save.ID.ToString(), save.RegionID.ToString(), SavedQuadsDirectoryName);
            if (!Directory.Exists(quadsDirectory))
                return DateTime.MinValue;

            // An interrupted save leaves a temporary file here, which holds no saved blocks.
            return Directory.GetFiles(quadsDirectory, SavedQuadFilePattern)
                .Select(File.GetLastWriteTimeUtc)
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();
        }

        public void CreateWorldSave(string name, int worldSeed)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("World name is null or empty.", nameof(name));

            worldName = name;
            seed = worldSeed;
            ID = Guid.NewGuid();
            RegionID = Guid.NewGuid();
            WriteWorldSave();
        }

        public void GenerateWorldSave()
        {
            if (string.IsNullOrWhiteSpace(worldName))
                GetWorldName();

            if (seed == 0)
                GetWorldSeed();

            if (ID == Guid.Empty)
                ID = Guid.NewGuid();
            if (RegionID == Guid.Empty)
                RegionID = Guid.NewGuid();

            WriteWorldSave();
        }

        public void DetectWorldSaves()
        {
            string savesDirectory = GameManager.settings.savesWorldDirectory;
            Directory.CreateDirectory(savesDirectory);
            worldSaves.Clear();
            detectedSaves.Clear();

            foreach (string worldRoot in Directory.GetDirectories(savesDirectory))
            {
                string worldDataPath = Path.Combine(worldRoot, currentWorldDataFile);
                if (!File.Exists(worldDataPath))
                {
                    Console.WriteLine($"Save folder skipped, it has no {currentWorldDataFile}: {worldRoot}");
                    continue;
                }

                WorldSaveData data = ReadWorldSave(worldDataPath);
                if (!worldSaves.TryAdd(data.ID, data.Name))
                    throw new InvalidDataException($"Duplicate world ID '{data.ID}' was found at {worldDataPath}.");

                detectedSaves.Add(data);
                Console.WriteLine($"Detected world save: {data.Name}, id: {data.ID}");
            }
        }

        public void LoadWorldSave(Guid id)
        {
            string worldRoot = Path.Combine(GameManager.settings.savesWorldDirectory, id.ToString());
            string worldDataPath = Path.Combine(worldRoot, currentWorldDataFile);
            WorldSaveData data = ReadWorldSave(worldDataPath);

            if (data.ID != id)
                throw new InvalidDataException($"World file ID '{data.ID}' does not match directory ID '{id}'.");

            ID = data.ID;
            RegionID = data.RegionID;
            worldName = data.Name;
            seed = data.Seed;
            currentWorldSaveDirectory = worldRoot;

            CreateRegionDirectories(worldRoot);
            Console.WriteLine($"Loaded world save: {worldName}, id: {ID}, seed: {seed}");
        }

        public void GetWorldName()
        {
            while (true)
            {
                Console.WriteLine(EngineMessages.EnterWorldName);
                string? input = Console.ReadLine();
                if (!IsLatinAlphabet(input))
                {
                    Console.WriteLine(EngineMessages.WorldNameLatinOnly);
                    continue;
                }

                if (worldSaves.Values.Contains(input, StringComparer.OrdinalIgnoreCase))
                {
                    Console.WriteLine(EngineMessages.WorldNameInUse);
                    continue;
                }

                worldName = input;
                return;
            }
        }

        public void GetWorldSeed()
        {
            Console.WriteLine(EngineMessages.EnterWorldSeed);
            string? input = Console.ReadLine();
            int parsedSeed;

            while (!int.TryParse(input, out parsedSeed))
            {
                Console.WriteLine(EngineMessages.WorldSeedInteger);
                input = Console.ReadLine();
            }

            seed = parsedSeed;
        }

        public static bool IsLatinAlphabet([NotNullWhen(true)] string? input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return false;

            foreach (char character in input)
            {
                if (!char.IsAsciiLetter(character))
                    return false;
            }

            return true;
        }

        private void WriteWorldSave()
        {
            Console.WriteLine($"Generating world {worldName} with seed: {seed}, id: {ID}, region: {RegionID}");

            string worldRoot = Path.Combine(GameManager.settings.savesWorldDirectory, ID.ToString());
            Directory.CreateDirectory(worldRoot);
            currentWorldSaveDirectory = worldRoot;

            WriteWorldDataFile(worldRoot, new[]
            {
                ID.ToString(),
                RegionID.ToString(),
                worldName,
                seed.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });

            CreateRegionDirectories(worldRoot);
        }

        // A partial world.txt stops every later start, so the file is moved into place only when whole.
        private void WriteWorldDataFile(string worldRoot, string[] lines)
        {
            string temporaryPath = Path.Combine(worldRoot, $".{currentWorldDataFile}.{Path.GetRandomFileName()}.tmp");
            try
            {
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream))
                {
                    foreach (string line in lines)
                        writer.WriteLine(line);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                publishWorldFile(temporaryPath, Path.Combine(worldRoot, currentWorldDataFile));
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        private void CreateRegionDirectories(string worldRoot)
        {
            string regionDirectory = Path.Combine(worldRoot, RegionID.ToString());
            Directory.CreateDirectory(regionDirectory);
            Directory.CreateDirectory(Path.Combine(regionDirectory, currentWorldSavedChunksSubDirectory));
        }

        private static WorldSaveData ReadWorldSave(string worldDataPath)
        {
            if (!File.Exists(worldDataPath))
                throw new FileNotFoundException("World data file was not found.", worldDataPath);

            string[] lines = File.ReadAllLines(worldDataPath);
            if (lines.Length != 4)
                throw new InvalidDataException($"World data file must contain four lines: {worldDataPath}");
            if (!Guid.TryParse(lines[0], out Guid id))
                throw new InvalidDataException($"World ID is invalid in {worldDataPath}.");
            if (!Guid.TryParse(lines[1], out Guid regionId))
                throw new InvalidDataException($"Region ID is invalid in {worldDataPath}.");
            if (string.IsNullOrWhiteSpace(lines[2]))
                throw new InvalidDataException($"World name is empty in {worldDataPath}.");
            if (!int.TryParse(lines[3], out int worldSeed))
                throw new InvalidDataException($"World seed is invalid in {worldDataPath}.");

            return new WorldSaveData(id, regionId, lines[2], worldSeed);
        }

        private readonly record struct WorldSaveData(Guid ID, Guid RegionID, string Name, int Seed);
    }
}
