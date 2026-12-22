using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using MVoxelEngine1.Infrastructure.Models;

namespace MVoxelEngine1.Infrastructure.Flags
{
    internal static class FlagDescriptors
    {
        public static readonly FlagDescriptor[] All = new FlagDescriptor[]
        {
            new FlagDescriptor("game", (f, v) => { f.game = v; return true; }),
            new FlagDescriptor("gameDataDirectory", (f, v) => { f.gameDataDirectory = v; return true; }),
            new FlagDescriptor("worldName", (f, v) => { f.worldName = v; return true; }),
            new FlagDescriptor("seed", (f, v) =>
            {
                if (!int.TryParse(v, out var x))
                    return false;
                f.seed = x;
                return true;
            }),
            new FlagDescriptor("benchmarkOutput", (f, v) => { f.benchmarkOutput = v; return true; }),
            new FlagDescriptor("allocationValidationOutput", (f, v) => { f.allocationValidationOutput = v; return true; }),
            new FlagDescriptor("graphicsBenchmarkOutput", (f, v) => { f.graphicsBenchmarkOutput = v; return true; }),
            new FlagDescriptor("faceManifestOutput", (f, v) => { f.faceManifestOutput = v; return true; }),
            new FlagDescriptor("simulatedGpuUploadOutput", (f, v) => { f.simulatedGpuUploadOutput = v; return true; }),
            new FlagDescriptor("simulatedInput", (f, v) => { f.simulatedInput = v; return true; }),
            new FlagDescriptor("simulatedFrameRate", (f, v) =>
            {
                if (!int.TryParse(v, out var x))
                    return false;
                f.simulatedFrameRate = x;
                return true;
            }),
            new FlagDescriptor("simulatedGpuWriterDelayMilliseconds", (f, v) =>
            {
                if (!int.TryParse(v, out var x))
                    return false;
                f.simulatedGpuWriterDelayMilliseconds = x;
                return true;
            }),
            new FlagDescriptor("simulatedGpuWriterFailAfterRecords", (f, v) =>
            {
                if (!int.TryParse(v, out var x))
                    return false;
                f.simulatedGpuWriterFailAfterRecords = x;
                return true;
            }),
            new FlagDescriptor("faceGenerationMode", (f, v) =>
            {
                if (!(Enum.TryParse<FaceGenerationMode>(v, true, out var x) && Enum.IsDefined(x)))
                    return false;
                f.faceGenerationMode = x;
                return true;
            }),
            new FlagDescriptor("windowWidth", (f, v) =>
            {
                if (!int.TryParse(v, out var x))
                    return false;
                f.windowWidth = x;
                return true;
            }),
            new FlagDescriptor("windowHeight", (f, v) =>
            {
                if (!int.TryParse(v, out var x))
                    return false;
                f.windowHeight = x;
                return true;
            }),
            new FlagDescriptor("worldGenWorkersPerCore", (f, v) => { f.worldGenWorkersPerCore = ParseWorkerMultiplier(v); return true; }),
            new FlagDescriptor("WorldGenWorkersPerCoreInitial", (f, v) => { f.worldGenWorkersPerCoreInitial = ParseWorkerMultiplier(v); return true; }),
            new FlagDescriptor("meshRenderWorkersPerCore", (f, v) => { f.meshRenderWorkersPerCore = ParseWorkerMultiplier(v); return true; }),
            new FlagDescriptor("MeshRenderWorkersPerCoreInitial", (f, v) => { f.meshRenderWorkersPerCoreInitial = ParseWorkerMultiplier(v); return true; }),
            new FlagDescriptor("renderStreamingIfAllowed", (f, v) =>
            {
                if (!bool.TryParse(v, out var x))
                    return false;
                f.renderStreamingIfAllowed = x;
                return true;
            }),
            new FlagDescriptor("GCConcurrent", (f, v) =>
            {
                if (!Enum.TryParse<GCConcurrent>(v, true, out var x))
                    return false;
                f.GCConcurrent = x;
                return true;
            }),
            new FlagDescriptor("GCLatencyMode", (f, v) =>
            {
                if (!Enum.TryParse<GCLatencyMode>(v, true, out var x))
                    return false;
                f.GCLatencyMode = x;
                return true;
            }),
            new FlagDescriptor("GCHeapHardLimit", (f, v) => { f.GCHeapHardLimit = v; return true; }),
            new FlagDescriptor("GCHeapAffinitizeMask", (f, v) => { f.GCHeapAffinitizeMask = v; return true; }),
            new FlagDescriptor("GCLargeObjectHeapCompactionMode", (f, v) =>
            {
                if (!Enum.TryParse<GCLargeObjectHeapCompactionMode>(v, true, out var x))
                    return false;
                f.GCLargeObjectHeapCompactionMode = x;
                return true;
            }),
            new FlagDescriptor("GCHeapSegmentSize", (f, v) => { f.GCHeapSegmentSize = v; return true; }),
            new FlagDescriptor("GCStress", (f, v) => { f.GCStress = v; return true; }),
            new FlagDescriptor("GCLogEnabled", (f, v) =>
            {
                if (!Enum.TryParse<GCLogEnabled>(v, true, out var x))
                    return false;
                f.GCLogEnabled = x;
                return true;
            }),
            new FlagDescriptor("GCLogFile", (f, v) => { f.GCLogFile = v; return true; }),
            new FlagDescriptor("GCHeapCount", (f, v) => { f.GCHeapCount = v; return true; }),
            new FlagDescriptor("GCMode", (f, v) =>
            {
                if (!Enum.TryParse<GCMode>(v, true, out var x))
                    return false;
                f.GCMode = x;
                return true;
            }),
        };
        private static readonly Dictionary<string, FlagDescriptor> _byName = CreateLookup();
        private static float? ParseWorkerMultiplier(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;
            // Existing environment files use a decimal comma. Treat it as a
            // decimal separator in every culture, never as a thousands separator.
            string normalized = value.Contains(',',StringComparison.Ordinal) ? value.Replace(',', '.') : value;
            if (!float.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out float result))
                throw new FormatException("The worker multiplier must be a decimal number.");
            if (!float.IsFinite(result) || result < 0)
                throw new ArgumentOutOfRangeException(nameof(value), "The worker multiplier must be finite and nonnegative.");
            return result;
        }

        private static Dictionary<string, FlagDescriptor> CreateLookup()
        {
            var dict = new Dictionary<string, FlagDescriptor>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in All)
                dict[d.Name] = d;
            return dict;
        }

        public static bool TryGet(string name, [NotNullWhen(true)] out FlagDescriptor? descriptor) => _byName.TryGetValue(name, out descriptor);
        public static void Apply(ProgramFlags flags, string name, string value, TextWriter messages)
        {
            if (!TryGet(name, out var d))
                messages.WriteLine($"Unknown option ignored: {name}");
            // An empty value means "not set", which the environment file has for many options.
            else if (!d.Apply(flags, value) && value.Length != 0)
                messages.WriteLine($"Option {name} ignored, its value can't be read: {value}");
        }
    }
}
