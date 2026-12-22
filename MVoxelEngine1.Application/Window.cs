using MVoxelEngine1.Infrastructure.Resources;
using MVoxelEngine1.Application.Gameplay;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using MVoxelEngine1.Infrastructure.Models;
using MVoxelEngine1.Infrastructure.Managers;
using MVoxelEngine1.Graphics;
using MVoxelEngine1.Graphics.Terrain;
using MVoxelEngine1.Infrastructure.Loaders;
using MVoxelEngine1.Graphics.Textures;
using MVoxelEngine1.Infrastructure.Diagnostics;
using System.Diagnostics;
using MVoxelEngine1.WorldGeneration.Native;

namespace MVoxelEngine1.Application
{
    internal sealed class Window : GameWindow
    {
        // render pipeline
        NativeWorld? world;
        BlockTextureAtlas? blockTextureAtlas;
        ShaderProgram? shaderProgram;
        // player
        Player? player;
        WindowChunkPositionSink? chunkPositionSink;
        private NativeWorld World => world ?? throw new InvalidOperationException("The world is created when the window loads.");
        private ShaderProgram ShaderProgram => shaderProgram ?? throw new InvalidOperationException("The shader program is created when the window loads.");
        private Player Player => player ?? throw new InvalidOperationException("The player is created when the window loads.");
        private WindowChunkPositionSink ChunkPositionSink => chunkPositionSink ?? throw new InvalidOperationException("The chunk position sink is created when the window loads.");
        // settings
        int windowWidth;
        int windowHeight;
        bool benchmarkWritten;
        public static Window Create()
        {
            StartupPerformanceRecorder.RecordWindowConstruction();
            return new Window();
        }

        private Window() : base(GameWindowSettings.Default, NativeWindowSettings.Default)
        {
            // Load the settings
            LoadEnvironmentDefaultSettings();
            if (FlagManager.flags.windowWidth == null || FlagManager.flags.windowHeight == null)
            {
                throw new InvalidOperationException("windowWidth or windowHeight flag is null.");
            }

            windowWidth = FlagManager.flags.windowWidth.Value;
            windowHeight = FlagManager.flags.windowHeight.Value;
            // center window on monitor
            CenterWindow(new Vector2i(windowWidth, windowHeight));
        }

        protected override void OnResize(ResizeEventArgs e)
        {
            base.OnResize(e);
            GL.Viewport(0, 0, e.Width, e.Height);
            windowWidth = e.Width;
            windowHeight = e.Height;
        }

        protected override void OnLoad()
        {
            base.OnLoad();
            GameDataStartup.Load();
            // Initialize the Texture Atlases
            Console.WriteLine(EngineMessages.InitializingTextureAtlases);
            blockTextureAtlas = new BlockTextureAtlas();
            ChunkRender.terrainTextureAtlas = blockTextureAtlas;
            // Initialize the Shaders
            Console.WriteLine(EngineMessages.InitializingShaders);
            shaderProgram = new ShaderProgram("Default.vert", "Default.frag");
            // Bind the texture atlas
            int textureLocation = GL.GetUniformLocation(shaderProgram.ID, "textureAtlas");
            GL.Uniform1(textureLocation, 0);
            blockTextureAtlas.Bind();
            // Initialize the World rendering
            world = NativeWorld.CreateOpenGl(blockTextureAtlas);
            // Initialize the Player (and its Camera)
            Console.WriteLine(EngineMessages.InitializingPlayer);
            chunkPositionSink = new WindowChunkPositionSink(world);
            player = new Player(chunkPositionSink);
            // Initialize player chunk position explicitly (already done in Player ctor but keep explicit for clarity)
            world.PlayerChunkPosition = (0, 0, 0);
            // Enabling OpenGL options
            Console.WriteLine(EngineMessages.EnablingOpenGl);
            GL.Enable(EnableCap.DepthTest);
            GL.FrontFace(FrontFaceDirection.Cw);
            GL.Enable(EnableCap.CullFace);
            GL.CullFace(TriangleFace.Back);
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            CursorState = CursorState.Grabbed;
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing)
                    world?.Dispose();
            }
            finally
            {
                base.Dispose(disposing);
            }
        }

        protected override void OnUnload()
        {
            world?.Dispose();
            ChunkRender.ProcessPendingDeletes();
            base.OnUnload();
        }

        protected override void OnRenderFrame(FrameEventArgs args)
        {
            long renderStart = Stopwatch.GetTimestamp();
            GL.ClearColor(0.3f, 0f, 0.6f, 1f);
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            // transformation matrices
            Matrix4 model = Matrix4.Identity;
            Matrix4 view = Player.camera.GetViewMatrix();
            Matrix4 projection = Camera.GetProjectionMatrix((float)windowWidth / windowHeight);
            int modelLocation = GL.GetUniformLocation(ShaderProgram.ID, "model");
            int viewLocation = GL.GetUniformLocation(ShaderProgram.ID, "view");
            int projectionLocation = GL.GetUniformLocation(ShaderProgram.ID, "projection");
            GL.UniformMatrix4(modelLocation, true, ref model);
            GL.UniformMatrix4(viewLocation, true, ref view);
            GL.UniformMatrix4(projectionLocation, true, ref projection);
            World.Render(ShaderProgram);
            bool gpuStreamingStarted = StartupPerformanceRecorder.HasGpuStreamingStarted;
            Context.SwapBuffers();
            StartupPerformanceRecorder.RecordCameraAppearance();
            if (gpuStreamingStarted)
                StartupPerformanceRecorder.RecordFirstRender(Stopwatch.GetElapsedTime(renderStart));
            if (!benchmarkWritten && !string.IsNullOrWhiteSpace(FlagManager.flags.graphicsBenchmarkOutput) && StartupPerformanceRecorder.IsComplete)
            {
                StartupPerformanceRecorder.WriteSnapshot(FlagManager.flags.graphicsBenchmarkOutput);
                benchmarkWritten = true;
                Console.WriteLine($"Graphics benchmark metrics written to " + $"{Path.GetFullPath(FlagManager.flags.graphicsBenchmarkOutput)}");
                Close();
            }

            base.OnRenderFrame(args);
        }

        protected override void OnUpdateFrame(FrameEventArgs args)
        {
            MouseState mouse = MouseState;
            KeyboardState input = KeyboardState;
            base.OnUpdateFrame(args);
            Player.Update(input, mouse, args);
            ChunkPositionSink.Update();
        }

        private void LoadEnvironmentDefaultSettings()
        {
            ProgramFlags flags = FlagManager.flags;
            if (flags.windowWidth == null)
                throw new InvalidOperationException("windowWidth flag is null.");
            if (flags.windowHeight == null)
                throw new InvalidOperationException("windowHeight flag is null.");
            windowWidth = flags.windowWidth.Value;
            windowHeight = flags.windowHeight.Value;
        }
    }
}
