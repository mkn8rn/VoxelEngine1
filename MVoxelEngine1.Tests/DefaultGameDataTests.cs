using System.Buffers.Binary;
using System.Text.Json;
using MVoxelEngine1.Infrastructure.Loaders;
using MVoxelEngine1.Infrastructure.Managers;

namespace MVoxelEngine1.Tests
{
    public class DefaultGameDataTests
    {
        [Fact]
        public void DefaultGameLoadsWithResolvedDirectories()
        {
            string defaultGame = LoadDefaultGame(TestPaths.GameDataRoot);
            var settings = GameManager.settings;

            Assert.Equal(Path.GetFullPath(TestPaths.GameDataRoot), settings.gameDataDirectory);
            Assert.Equal(Path.GetFullPath(defaultGame), settings.loadedGameDirectory);
            Assert.Equal(160, settings.chunkMaxX);
            Assert.Equal(160, settings.chunkMaxY);
            Assert.Equal(160, settings.chunkMaxZ);
            Assert.True(Directory.Exists(settings.assetsBaseBlockTexturesDirectory));
            Assert.True(Directory.Exists(settings.assetsBlockTexturesDirectory));
            Assert.True(Directory.Exists(settings.dataBlockTypesDirectory));
            Assert.True(Directory.Exists(settings.dataBiomeTypesDirectory));
            Assert.True(Directory.Exists(settings.savesWorldDirectory));
            Assert.True(Directory.Exists(settings.savesCharactersDirectory));
        }

        [Fact]
        public void DefaultGameJsonFilesHaveExpectedRootKinds()
        {
            string defaultGame = LoadDefaultGame(TestPaths.GameDataRoot);
            var jsonOptions = new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            };

            string defaultsFile = Path.Combine(defaultGame, "Defaults.txt");
            AssertJsonRoot(defaultsFile, JsonValueKind.Object, jsonOptions);

            string dataDirectory = Path.Combine(defaultGame, "Data");
            string[] dataFiles = Directory.GetFiles(dataDirectory, "*.txt", SearchOption.AllDirectories);
            Assert.NotEmpty(dataFiles);

            foreach (string dataFile in dataFiles)
            {
                JsonValueKind expectedKind = Path.GetFileName(dataFile).Equals("GenerationRules.txt", StringComparison.OrdinalIgnoreCase)
                    ? JsonValueKind.Array
                    : JsonValueKind.Object;
                AssertJsonRoot(dataFile, expectedKind, jsonOptions);
            }
        }

        [Fact]
        public void DefaultGamePngTexturesMatchDeclaredTileSize()
        {
            string defaultGame = LoadDefaultGame(TestPaths.GameDataRoot);
            var settings = GameManager.settings;
            string texturesDirectory = Path.Combine(defaultGame, "Assets", "Textures", "Blocks");
            string[] textureFiles = Directory.GetFiles(texturesDirectory, "*.png", SearchOption.AllDirectories);
            Assert.NotEmpty(textureFiles);
            Assert.Equal(".png", settings.textureFileExtension);

            byte[] expectedSignature = [137, 80, 78, 71, 13, 10, 26, 10];
            foreach (string textureFile in textureFiles)
            {
                byte[] header = File.ReadAllBytes(textureFile).Take(24).ToArray();
                Assert.Equal(24, header.Length);
                Assert.Equal(expectedSignature, header[..8]);
                Assert.Equal(settings.blockTileWidth, BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4)));
                Assert.Equal(settings.blockTileHeight, BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4)));
            }
        }

        [Fact]
        public void WorldSaveRoundTripsTheFourLineFormat()
        {
            using TestWorkspace workspace = TestPaths.CreateWorkspace();
            string defaultGame = LoadDefaultGame(workspace.GameDataRoot);

            var writer = new WorldLoader();
            writer.CreateWorldSave("RoundTrip", 123456);

            string worldFile = Path.Combine(defaultGame, "Saves", "Worlds", writer.ID.ToString(), "world.txt");
            string[] lines = File.ReadAllLines(worldFile);
            Assert.Equal(4, lines.Length);
            Assert.Equal(writer.ID, Guid.Parse(lines[0]));
            Assert.Equal(writer.RegionID, Guid.Parse(lines[1]));
            Assert.Equal("RoundTrip", lines[2]);
            Assert.Equal(123456, int.Parse(lines[3],System.Globalization.CultureInfo.CurrentCulture));

            var reader = new WorldLoader();
            reader.LoadWorldSave(writer.ID);
            Assert.Equal(writer.ID, reader.ID);
            Assert.Equal(writer.RegionID, reader.RegionID);
            Assert.Equal("RoundTrip", reader.worldName);
            Assert.Equal(123456, reader.seed);
        }

        [Fact]
        public void AWorldFileThatFailsBeforeItsMoveLeavesEveryOtherWorldUsable()
        {
            using TestWorkspace workspace = TestPaths.CreateWorkspace();
            string defaultGame = LoadDefaultGame(workspace.GameDataRoot);
            string worldsDirectory = Path.Combine(defaultGame, "Saves", "Worlds");
            var older = new WorldLoader();
            older.CreateWorldSave("Older", 1);

            var failing = new WorldLoader((temporaryPath, finalPath) =>
            {
                Assert.Equal(4, File.ReadAllLines(temporaryPath).Length);
                throw new IOException("Requested world file publication failure.");
            });
            Assert.Throws<IOException>(() => failing.CreateWorldSave("Broken", 2));

            Assert.Empty(Directory.GetFiles(Path.Combine(worldsDirectory, failing.ID.ToString())));
            var reopened = new WorldLoader();
            reopened.ChooseWorld("Older", 1);
            Assert.Equal(older.ID, reopened.ID);
            var created = new WorldLoader();
            created.ChooseWorld("Broken", 2);
            Assert.NotEqual(failing.ID, created.ID);
            Assert.True(File.Exists(Path.Combine(worldsDirectory, created.ID.ToString(), "world.txt")));
        }

        [Fact]
        public void ANegativeSeedWrittenUnderCroatianOpensUnderEveryCulture()
        {
            using TestWorkspace workspace = TestPaths.CreateWorkspace();
            _ = LoadDefaultGame(workspace.GameDataRoot);
            var croatian = System.Globalization.CultureInfo.GetCultureInfo("hr-HR");
            var american = System.Globalization.CultureInfo.GetCultureInfo("en-US");
            System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = croatian;
                Assert.NotEqual("-", croatian.NumberFormat.NegativeSign, StringComparer.Ordinal);
                var writer = new WorldLoader();
                writer.CreateWorldSave("Negative", -5);

                foreach (System.Globalization.CultureInfo culture in new[] { american, croatian })
                {
                    System.Globalization.CultureInfo.CurrentCulture = culture;
                    var reader = new WorldLoader();
                    reader.LoadWorldSave(writer.ID);
                    Assert.Equal(-5, reader.seed);
                }
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public void ARequestedNameAndSeedReuseTheSavedWorld()
        {
            using TestWorkspace workspace = TestPaths.CreateWorkspace();
            string defaultGame = LoadDefaultGame(workspace.GameDataRoot);
            string worldsDirectory = Path.Combine(defaultGame, "Saves", "Worlds");
            int foldersBefore = Directory.GetDirectories(worldsDirectory).Length;

            var first = new WorldLoader();
            first.ChooseWorld("Same", 5);
            var second = new WorldLoader();
            second.ChooseWorld("Same", 5);

            Assert.Equal(first.ID, second.ID);
            Assert.Equal(foldersBefore + 1, Directory.GetDirectories(worldsDirectory).Length);

            var other = new WorldLoader();
            other.ChooseWorld("Same", 6);
            Assert.NotEqual(first.ID, other.ID);
        }

        [Fact]
        public void ARequestedNameAndSeedPreferTheSaveThatHasSavedBlocks()
        {
            using TestWorkspace workspace = TestPaths.CreateWorkspace();
            string defaultGame = LoadDefaultGame(workspace.GameDataRoot);
            string worldsDirectory = Path.Combine(defaultGame, "Saves", "Worlds");
            var older = new WorldLoader();
            older.CreateWorldSave("Same", 5);
            var newer = new WorldLoader();
            newer.CreateWorldSave("Same", 5);

            string quadsDirectory = Path.Combine(worldsDirectory, older.ID.ToString(), older.RegionID.ToString(), WorldLoader.SavedQuadsDirectoryName);
            Directory.CreateDirectory(quadsDirectory);
            string quadFile = Path.Combine(quadsDirectory, "quad0x0.bin");
            File.WriteAllBytes(quadFile, []);
            var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(worldsDirectory, older.ID.ToString(), "world.txt"), created);
            File.SetLastWriteTimeUtc(quadFile, created.AddHours(1));
            File.SetLastWriteTimeUtc(Path.Combine(worldsDirectory, newer.ID.ToString(), "world.txt"), created.AddHours(2));

            var loader = new WorldLoader();
            loader.ChooseWorld("Same", 5);

            Assert.Equal(older.ID, loader.ID);
        }

        [Fact]
        public void ATemporaryFileLeftByAnInterruptedSaveIsNotASavedBlock()
        {
            using TestWorkspace workspace = TestPaths.CreateWorkspace();
            string defaultGame = LoadDefaultGame(workspace.GameDataRoot);
            string worldsDirectory = Path.Combine(defaultGame, "Saves", "Worlds");
            var saved = new WorldLoader();
            saved.CreateWorldSave("Same", 5);
            var interrupted = new WorldLoader();
            interrupted.CreateWorldSave("Same", 5);

            var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach ((WorldLoader world, string fileName, int hours) in new[] { (saved, "quad0x0.bin", 1), (interrupted, ".quad0x0.bin.abc.tmp", 2) })
            {
                string quadsDirectory = Path.Combine(worldsDirectory, world.ID.ToString(), world.RegionID.ToString(), WorldLoader.SavedQuadsDirectoryName);
                Directory.CreateDirectory(quadsDirectory);
                string file = Path.Combine(quadsDirectory, fileName);
                File.WriteAllBytes(file, []);
                File.SetLastWriteTimeUtc(file, created.AddHours(hours));
            }

            var loader = new WorldLoader();
            loader.ChooseWorld("Same", 5);

            Assert.Equal(saved.ID, loader.ID);
        }

        [Fact]
        public void AWorldNamedAfterANegativeSeedIsFoundUnderAnotherCulture()
        {
            using TestWorkspace workspace = TestPaths.CreateWorkspace();
            _ = LoadDefaultGame(workspace.GameDataRoot);
            System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("hr-HR");
                var first = new WorldLoader();
                first.ChooseWorld(null, -5);

                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
                var second = new WorldLoader();
                second.ChooseWorld(null, -5);

                Assert.Equal("World-5", first.worldName);
                Assert.Equal(first.ID, second.ID);
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public void EachListNumberLoadsTheSaveShownAtThatNumber()
        {
            using TestWorkspace workspace = TestPaths.CreateWorkspace();
            _ = LoadDefaultGame(workspace.GameDataRoot);
            new WorldLoader().CreateWorldSave("Same", 5);
            new WorldLoader().CreateWorldSave("Same", 6);

            (int seed, string listing) first = PickWorld(1);
            (int seed, string listing) second = PickWorld(2);

            Assert.NotEqual(first.seed, second.seed);
            Assert.Contains($"1. Same, seed: {first.seed}", first.listing, StringComparison.Ordinal);
            Assert.Contains($"2. Same, seed: {second.seed}", second.listing, StringComparison.Ordinal);
        }

        private static (int seed, string listing) PickWorld(int number)
        {
            TextReader originalInput = Console.In;
            TextWriter originalOutput = Console.Out;
            using var input = new StringReader($"{number}{Environment.NewLine}");
            using var output = new StringWriter(System.Globalization.CultureInfo.CurrentCulture);
            try
            {
                Console.SetIn(input);
                Console.SetOut(output);
                var loader = new WorldLoader();
                loader.ChooseWorld();
                return (loader.seed, output.ToString());
            }
            finally
            {
                Console.SetIn(originalInput);
                Console.SetOut(originalOutput);
            }
        }

        private static string LoadDefaultGame(string gameDataRoot)
        {
            Assert.True(Directory.Exists(gameDataRoot), $"GameData directory was not copied to {gameDataRoot}.");
            GameManager.Initialize(gameDataRoot);
            string defaultGame = GameManager.SelectGameFolder("Default");
            GameManager.LoadGameDefaultSettings(defaultGame);
            return defaultGame;
        }

        private static void AssertJsonRoot(string path, JsonValueKind expectedKind, JsonDocumentOptions options)
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path), options);
            Assert.Equal(expectedKind, document.RootElement.ValueKind);
        }
    }
}
