using MVoxelEngine1.Infrastructure.Managers;
using MVoxelEngine1.Infrastructure.Flags;
using MVoxelEngine1.Infrastructure.Diagnostics;
using MVoxelEngine1.Infrastructure.Models;
using MVoxelEngine1.Infrastructure.Models.Simulation;
using MVoxelEngine1.Application.Simulation;
using System;
using System.Runtime;

namespace MVoxelEngine1.Application
{
    static class Program
    {
        static void Main(string[] args)
        {
            Environment.SetEnvironmentVariable("APP_ENVIRONMENT", "Development");
            ConsoleFlags.Parse(args);
            EnvironmentFlags.LoadEnvironmentFlags();
            FlagManager.ApplyFlags(args);

            if (!string.IsNullOrWhiteSpace(FlagManager.flags.allocationValidationOutput) ||
                !string.IsNullOrWhiteSpace(FlagManager.flags.faceManifestOutput) ||
                !string.IsNullOrWhiteSpace(FlagManager.flags.simulatedGpuUploadOutput) ||
                !string.IsNullOrWhiteSpace(FlagManager.flags.benchmarkOutput))
                StartupPerformanceRecorder.ForbidGraphics();

            if (TryRunHeadlessMode())
                return;

            if (!string.IsNullOrWhiteSpace(
                    FlagManager.flags.graphicsBenchmarkOutput))
            {
                ValidateBenchmarkFlags(headless: false);
                StartupPerformanceRecorder.Begin(
                    FlagManager.flags.game ?? throw new InvalidOperationException("The benchmark game is not set."),
                    FlagManager.flags.seed ?? throw new InvalidOperationException("The benchmark seed is not set."),
                    openGlCallsAllowed: true);
            }

            using (Window game = Window.Create())
            {
                game.Run();
            }
        }

        private static bool TryRunHeadlessMode()
        {
            if (!string.IsNullOrWhiteSpace(FlagManager.flags.allocationValidationOutput))
            {
                ValidateAllocationFlags();
                HeadlessAllocationValidationRunner.Run(FlagManager.flags.allocationValidationOutput);
                return true;
            }
            string? faceManifestOutput = FlagManager.flags.faceManifestOutput;
            if (!string.IsNullOrWhiteSpace(faceManifestOutput))
            {
                RunFaceManifest(faceManifestOutput);
                return true;
            }
            string? simulatedGpuUploadOutput = FlagManager.flags.simulatedGpuUploadOutput;
            if (!string.IsNullOrWhiteSpace(simulatedGpuUploadOutput))
            {
                RunSimulatedUpload(simulatedGpuUploadOutput);
                return true;
            }
            string? benchmarkOutput = FlagManager.flags.benchmarkOutput;
            if (!string.IsNullOrWhiteSpace(benchmarkOutput))
            {
                RunHeadlessBenchmark(benchmarkOutput);
                return true;
            }
            return false;
        }

        private static void RunFaceManifest(string outputPath)
        {
            ValidateFaceManifestFlags();
            string? inputScript = FlagManager.flags.simulatedInput;
            IReadOnlyList<TimedPlayerInputStep> steps =
                string.IsNullOrWhiteSpace(inputScript)
                    ? Array.Empty<TimedPlayerInputStep>()
                    : TimedPlayerInputScript.Parse(inputScript);
            FaceManifestRunner.Run(
                outputPath,
                inputScript,
                steps,
                GetSimulatedFrameRate());
        }

        private static void RunSimulatedUpload(string outputPath)
        {
            ValidateSimulatedGpuUploadFlags();
            string inputScript = string.IsNullOrWhiteSpace(FlagManager.flags.simulatedInput)
                ? TimedPlayerInputScript.DefaultScript
                : FlagManager.flags.simulatedInput;
            IReadOnlyList<TimedPlayerInputStep> steps = TimedPlayerInputScript.Parse(inputScript);
            int frameRate = GetSimulatedFrameRate();
            int writerDelayMilliseconds = FlagManager.flags.simulatedGpuWriterDelayMilliseconds ?? 0;
            if (writerDelayMilliseconds < 0 || writerDelayMilliseconds > 1000)
                throw new InvalidOperationException("The simulated GPU writer delay must be from 0 through 1000 milliseconds.");
            int? writerFailAfterRecords = FlagManager.flags.simulatedGpuWriterFailAfterRecords;
            if (writerFailAfterRecords is <= 0)
                throw new InvalidOperationException("The simulated GPU writer failure record count must be positive.");
            SimulatedGpuUploadRunner.Run(
                outputPath,
                inputScript,
                steps,
                frameRate,
                writerDelayMilliseconds,
                writerFailAfterRecords);
        }

        private static void RunHeadlessBenchmark(string outputPath)
        {
            ValidateBenchmarkFlags(headless: true);
            StartupPerformanceRecorder.Begin(
                FlagManager.flags.game ?? throw new InvalidOperationException("The benchmark game is not set."),
                FlagManager.flags.seed ?? throw new InvalidOperationException("The benchmark seed is not set."),
                openGlCallsAllowed: false);
            HeadlessGtrtBenchmarkRunner.Run(outputPath);
        }

        private static int GetSimulatedFrameRate()
        {
            int frameRate = FlagManager.flags.simulatedFrameRate ?? 60;
            if (frameRate <= 0 || frameRate > TimedPlayerMovementRunner.MaximumFrameRate)
                throw new InvalidOperationException("The simulated frame rate must be from 1 through 1000.");
            return frameRate;
        }

        private static void ValidateAllocationFlags()
        {
            ValidateBenchmarkFlags(headless: true);
            if (!string.IsNullOrWhiteSpace(FlagManager.flags.benchmarkOutput) ||
                !string.IsNullOrWhiteSpace(FlagManager.flags.faceManifestOutput) ||
                !string.IsNullOrWhiteSpace(FlagManager.flags.simulatedGpuUploadOutput))
                throw new InvalidOperationException("Allocation validation requires its own headless run.");
            if (FlagManager.flags.faceGenerationMode is not (null or FaceGenerationMode.Optimized))
                throw new InvalidOperationException("Allocation validation requires optimized native packets.");
        }

        private static void ValidateSimulatedGpuUploadFlags()
        {
            if (!string.IsNullOrWhiteSpace(FlagManager.flags.benchmarkOutput))
                throw new InvalidOperationException("Benchmark mode and simulated GPU upload mode cannot run together.");
            if (!string.IsNullOrWhiteSpace(
                    FlagManager.flags.graphicsBenchmarkOutput))
            {
                throw new InvalidOperationException(
                    "Graphics benchmark mode and simulated GPU upload mode cannot run together.");
            }
            if (string.IsNullOrWhiteSpace(FlagManager.flags.game))
                throw new InvalidOperationException("The simulated GPU upload game is not set.");
            if (string.IsNullOrWhiteSpace(FlagManager.flags.worldName))
                throw new InvalidOperationException("The simulated GPU upload world name is not set.");
            if (!FlagManager.flags.seed.HasValue)
                throw new InvalidOperationException("The simulated GPU upload seed is not set.");
            if (FlagManager.flags.renderStreamingIfAllowed is null)
                throw new InvalidOperationException("The render streaming flag is not set.");
            if (FlagManager.flags.windowWidth is null || FlagManager.flags.windowWidth <= 0)
                throw new InvalidOperationException("The simulated window width must be positive.");
            if (FlagManager.flags.windowHeight is null || FlagManager.flags.windowHeight <= 0)
                throw new InvalidOperationException("The simulated window height must be positive.");
        }

        private static void ValidateFaceManifestFlags()
        {
            if (!string.IsNullOrWhiteSpace(FlagManager.flags.benchmarkOutput))
                throw new InvalidOperationException("Benchmark mode and face manifest mode cannot run together.");
            if (!string.IsNullOrWhiteSpace(
                    FlagManager.flags.graphicsBenchmarkOutput))
            {
                throw new InvalidOperationException(
                    "Graphics benchmark mode and face manifest mode cannot run together.");
            }
            if (!string.IsNullOrWhiteSpace(FlagManager.flags.simulatedGpuUploadOutput))
                throw new InvalidOperationException("Simulated GPU upload mode and face manifest mode cannot run together.");
            if (string.IsNullOrWhiteSpace(FlagManager.flags.game))
                throw new InvalidOperationException("The face manifest game is not set.");
            if (string.IsNullOrWhiteSpace(FlagManager.flags.worldName))
                throw new InvalidOperationException("The face manifest world name is not set.");
            if (!FlagManager.flags.seed.HasValue)
                throw new InvalidOperationException("The face manifest seed is not set.");
            if (!FlagManager.flags.faceGenerationMode.HasValue)
                throw new InvalidOperationException("The face generation mode is not set.");
            if (FlagManager.flags.renderStreamingIfAllowed is not false)
                throw new InvalidOperationException("Face manifest mode requires renderStreamingIfAllowed=false.");
        }

        private static void ValidateBenchmarkFlags(bool headless)
        {
            if (string.IsNullOrWhiteSpace(FlagManager.flags.game))
                throw new InvalidOperationException("Benchmark game is not set.");
            if (string.IsNullOrWhiteSpace(FlagManager.flags.worldName))
                throw new InvalidOperationException("Benchmark world name is not set.");
            if (!FlagManager.flags.seed.HasValue)
                throw new InvalidOperationException("Benchmark seed is not set.");
            if (FlagManager.flags.renderStreamingIfAllowed is not false)
            {
                throw new InvalidOperationException(
                    "Benchmark mode requires renderStreamingIfAllowed=false.");
            }
            if (headless && !string.IsNullOrWhiteSpace(
                    FlagManager.flags.graphicsBenchmarkOutput))
            {
                throw new InvalidOperationException(
                    "Headless and graphics benchmark modes cannot run together.");
            }
            if (!headless && !string.IsNullOrWhiteSpace(
                    FlagManager.flags.benchmarkOutput))
            {
                throw new InvalidOperationException(
                    "Headless and graphics benchmark modes cannot run together.");
            }
            if (!headless &&
                (FlagManager.flags.windowWidth is null ||
                 FlagManager.flags.windowWidth <= 0 ||
                 FlagManager.flags.windowHeight is null ||
                 FlagManager.flags.windowHeight <= 0))
            {
                throw new InvalidOperationException(
                    "Graphics benchmark window dimensions must be positive.");
            }
        }
    }
}
