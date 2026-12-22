using MVoxelEngine1.Graphics.Models;

namespace MVoxelEngine1.WorldGeneration.Native;

internal static class NativeVoxelMesh
{
    internal const int AxisX = 0;
    internal const int AxisY = 1;
    internal const int AxisZ = 2;
    private const int AxisCount = 3;

    internal static bool TryEmit(
        scoped ref NativeGtrtSessionView session,
        int chunkIndex,
        Span<int> negativeFaceScratch,
        Span<int> positiveFaceScratch,
        scoped ref NativeGeneratedFaceWriter writer)
    {
        for (int axis = 0; axis < AxisCount; axis++)
        {
            if (!TryEmitAxis(
                    ref session,
                    chunkIndex,
                    axis,
                    negativeFaceScratch,
                    positiveFaceScratch,
                    ref writer))
            {
                return false;
            }
        }

        return writer.Valid;
    }

    private static bool TryEmitAxis(
        scoped ref NativeGtrtSessionView session,
        int chunkIndex,
        int axis,
        Span<int> negativeFaceScratch,
        Span<int> positiveFaceScratch,
        scoped ref NativeGeneratedFaceWriter writer)
    {
        GetAxisDimensions(
            ref session,
            axis,
            out int normalSize,
            out int uSize,
            out int vSize,
            out byte negativeDirection,
            out byte positiveDirection);
        int planeCellCount = checked(uSize * vSize);
        if (negativeFaceScratch.Length < planeCellCount ||
            positiveFaceScratch.Length < planeCellCount)
        {
            session.Fail(NativeGtrtFailureCode.InvalidMeshWorkspace);
            return false;
        }
        return FinishTryEmitAxisPhase(ref session, chunkIndex, axis, negativeFaceScratch, positiveFaceScratch, ref writer, normalSize, uSize, vSize, negativeDirection, positiveDirection, planeCellCount);
    }

    private static bool TryFillMasks(
        scoped ref NativeGtrtSessionView session,
        int chunkIndex,
        int axis,
        int boundary,
        int normalSize,
        int uSize,
        int vSize,
        Span<int> negativeFaces,
        Span<int> positiveFaces)
    {
        for (int v = 0; v < vSize; v++)
        {
            int rowOffset = checked(v * uSize);
            for (int u = 0; u < uSize; u++)
            {
                if (!TryReadBoundaryBlocks(ref session, chunkIndex,
                        axis, boundary, u, v, out ushort lowerId,
                        out ushort upperId, out bool lowerOpaque,
                        out bool upperOpaque))
                    return false;

                int index = rowOffset + u;
                negativeFaces[index] = boundary < normalSize &&
                    upperId != 0 &&
                    NativeGeneratedTerrain.FaceVisible(
                        upperOpaque,
                        upperId,
                        lowerOpaque,
                        lowerId)
                    ? upperId
                    : 0;
                positiveFaces[index] = boundary > 0 &&
                    lowerId != 0 &&
                    NativeGeneratedTerrain.FaceVisible(
                        lowerOpaque,
                        lowerId,
                        upperOpaque,
                        upperId)
                    ? lowerId
                    : 0;
            }
        }

        return true;
    }

    internal static bool TryEmitMask(
        scoped ref NativeGtrtSessionView session,
        Span<int> faces,
        int uSize,
        int vSize,
        byte direction,
        int normalCoordinate,
        scoped ref NativeGeneratedFaceWriter writer)
    {
        for (int v = 0; v < vSize; v++)
        {
            for (int u = 0; u < uSize; u++)
            {
                int index = checked(v * uSize + u);
                int blockId = faces[index];
                if (blockId == 0)
                    continue;

                GrowAndClearRectangle(faces, uSize, vSize, u, v,
                    index, blockId, out int extentU, out int extentV);

                if (!session.TryGetBlockDescriptor(
                        checked((ushort)blockId),
                        out NativeBlockDescriptor descriptor))
                {
                    session.Fail(NativeGtrtFailureCode.InvalidGeneratedMesh);
                    return false;
                }
                GetAnchor(
                    direction,
                    normalCoordinate,
                    u,
                    v,
                    extentU,
                    extentV,
                    out int anchorX,
                    out int anchorY,
                    out int anchorZ);
                writer.EmitBlockRectangle(
                    in descriptor,
                    direction,
                    anchorX,
                    anchorY,
                    anchorZ,
                    extentU,
                    extentV);
                if (!writer.Valid)
                {
                    session.Fail(NativeGtrtFailureCode.InvalidGeneratedMesh);
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryReadBoundaryBlocks(
        scoped ref NativeGtrtSessionView session, int chunkIndex,
        int axis, int boundary, int u, int v,
        out ushort lowerId, out ushort upperId,
        out bool lowerOpaque, out bool upperOpaque)
    {
        lowerId = upperId = 0;
        lowerOpaque = upperOpaque = false;
        GetPairCoordinates(
            axis,
            boundary,
            u,
            v,
            out int lowerX,
            out int lowerY,
            out int lowerZ,
            out int upperX,
            out int upperY,
            out int upperZ);
        if (!NativeGeneratedTerrain.TryGetBlock(
                ref session,
                chunkIndex,
                lowerX,
                lowerY,
                lowerZ,
                out lowerId) ||
            !NativeGeneratedTerrain.TryGetBlock(
                ref session,
                chunkIndex,
                upperX,
                upperY,
                upperZ,
                out upperId) ||
            !session.TryIsBlockOpaque(
                lowerId,
                out lowerOpaque) ||
            !session.TryIsBlockOpaque(
                upperId,
                out upperOpaque))
        {
            session.Fail(NativeGtrtFailureCode.InvalidGeneratedMesh);
            return false;
        }
        return true;
    }

    private static void GrowAndClearRectangle(Span<int> faces,
        int uSize, int vSize, int u, int v, int index, int blockId,
        out int extentU, out int extentV)
    {
        extentU = 1;
        while (u + extentU < uSize &&
               faces[index + extentU] == blockId)
        {
            extentU++;
        }

        extentV = 1;
        while (v + extentV < vSize &&
               RowMatches(
                   faces,
                   uSize,
                   u,
                   v + extentV,
                   extentU,
                   blockId))
        {
            extentV++;
        }

        for (int offsetV = 0;
             offsetV < extentV;
             offsetV++)
        {
            faces.Slice(
                checked((v + offsetV) * uSize + u),
                extentU).Clear();
        }
    }

    private static bool RowMatches(
        ReadOnlySpan<int> faces,
        int uSize,
        int startU,
        int v,
        int extentU,
        int blockId)
    {
        int rowOffset = checked(v * uSize + startU);
        for (int offsetU = 0; offsetU < extentU; offsetU++)
        {
            if (faces[rowOffset + offsetU] != blockId)
                return false;
        }

        return true;
    }

    private static void GetAxisDimensions(
        scoped ref NativeGtrtSessionView session,
        int axis,
        out int normalSize,
        out int uSize,
        out int vSize,
        out byte negativeDirection,
        out byte positiveDirection)
    {
        switch (axis)
        {
            case AxisX:
                normalSize = session.ChunkSizeX;
                uSize = session.ChunkSizeZ;
                vSize = session.ChunkSizeY;
                negativeDirection = (byte)Faces.LEFT;
                positiveDirection = (byte)Faces.RIGHT;
                return;
            case AxisY:
                normalSize = session.ChunkSizeY;
                uSize = session.ChunkSizeX;
                vSize = session.ChunkSizeZ;
                negativeDirection = (byte)Faces.BOTTOM;
                positiveDirection = (byte)Faces.TOP;
                return;
            default:
                normalSize = session.ChunkSizeZ;
                uSize = session.ChunkSizeX;
                vSize = session.ChunkSizeY;
                negativeDirection = (byte)Faces.BACK;
                positiveDirection = (byte)Faces.FRONT;
                return;
        }
    }

    private static void GetPairCoordinates(
        int axis,
        int boundary,
        int u,
        int v,
        out int lowerX,
        out int lowerY,
        out int lowerZ,
        out int upperX,
        out int upperY,
        out int upperZ)
    {
        switch (axis)
        {
            case AxisX:
                lowerX = boundary - 1;
                lowerY = v;
                lowerZ = u;
                upperX = boundary;
                upperY = v;
                upperZ = u;
                return;
            case AxisY:
                lowerX = u;
                lowerY = boundary - 1;
                lowerZ = v;
                upperX = u;
                upperY = boundary;
                upperZ = v;
                return;
            default:
                lowerX = u;
                lowerY = v;
                lowerZ = boundary - 1;
                upperX = u;
                upperY = v;
                upperZ = boundary;
                return;
        }
    }

    internal static void GetAnchor(
        byte direction,
        int normalCoordinate,
        int u,
        int v,
        int extentU,
        int extentV,
        out int x,
        out int y,
        out int z)
    {
        switch (direction)
        {
            case (byte)Faces.LEFT:
                x = normalCoordinate;
                y = v;
                z = u;
                return;
            case (byte)Faces.RIGHT:
                x = normalCoordinate;
                y = v;
                z = u + extentU - 1;
                return;
            case (byte)Faces.BOTTOM:
                x = u;
                y = normalCoordinate;
                z = v;
                return;
            case (byte)Faces.TOP:
                x = u;
                y = normalCoordinate;
                z = v + extentV - 1;
                return;
            case (byte)Faces.BACK:
                x = u + extentU - 1;
                y = v;
                z = normalCoordinate;
                return;
            default:
                x = u;
                y = v;
                z = normalCoordinate;
                return;
        }
    }

    private static bool FinishTryEmitAxisPhase(scoped ref global::MVoxelEngine1.WorldGeneration.Native.NativeGtrtSessionView session, int chunkIndex, int axis, global::System.Span<int> negativeFaceScratch, global::System.Span<int> positiveFaceScratch, scoped ref global::MVoxelEngine1.WorldGeneration.Native.NativeGeneratedFaceWriter writer, int normalSize, int uSize, int vSize, byte negativeDirection, byte positiveDirection, int planeCellCount)
    {

        Span<int> negativeFaces = negativeFaceScratch.Slice(
            0,
            planeCellCount);
        Span<int> positiveFaces = positiveFaceScratch.Slice(
            0,
            planeCellCount);
        for (int boundary = 0; boundary <= normalSize; boundary++)
        {
            if (!TryFillMasks(
                    ref session,
                    chunkIndex,
                    axis,
                    boundary,
                    normalSize,
                    uSize,
                    vSize,
                    negativeFaces,
                    positiveFaces))
            {
                return false;
            }

            if (boundary < normalSize &&
                !TryEmitMask(
                    ref session,
                    negativeFaces,
                    uSize,
                    vSize,
                    negativeDirection,
                    boundary,
                    ref writer))
            {
                return false;
            }
            if (boundary > 0 &&
                !TryEmitMask(
                    ref session,
                    positiveFaces,
                    uSize,
                    vSize,
                    positiveDirection,
                    boundary - 1,
                    ref writer))
            {
                return false;
            }
        }

        return true;

    }
}
