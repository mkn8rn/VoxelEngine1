using MVoxelEngine1.Infrastructure.Models;
using MVoxelEngine1.WorldGeneration.Native;

namespace MVoxelEngine1.Application.Gameplay
{
    // Keeps the player's latest chunk so that the window never waits for the world to rebuild.
    internal sealed class WindowChunkPositionSink(NativeWorld world) : IPlayerChunkPositionSink
    {
        public (int cx, int cy, int cz) PlayerChunkPosition { get; set; }

        internal void Update() => world.MoveInBackground(PlayerChunkPosition);
    }
}
