using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MVoxelEngine1.Graphics
{
    public class ShaderProgram
    {
        public int ID { get; set; }
        public ShaderProgram(string vertexShaderFilePath, string fragmentShaderFilePath)
        {
            ID = GL.CreateProgram();
            int vertexShader = GL.CreateShader(ShaderType.VertexShader);
            GL.ShaderSource(vertexShader, LoadShaderSource(vertexShaderFilePath));
            GL.CompileShader(vertexShader);
            CheckShaderCompileStatus(vertexShader);

            int fragmentShader = GL.CreateShader(ShaderType.FragmentShader);
            GL.ShaderSource(fragmentShader, LoadShaderSource(fragmentShaderFilePath));
            GL.CompileShader(fragmentShader);
            CheckShaderCompileStatus(fragmentShader);

            GL.AttachShader(ID, vertexShader);
            GL.AttachShader(ID, fragmentShader);

            GL.LinkProgram(ID);
            CheckProgramLinkStatus(ID);

            GL.DeleteShader(vertexShader);
            GL.DeleteShader(fragmentShader);
        }

        private static void CheckShaderCompileStatus(int shader)
        {
            GL.GetShader(shader, ShaderParameter.CompileStatus, out int status);
            if (status == (int)All.False)
            {
                string infoLog = GL.GetShaderInfoLog(shader);
                Console.WriteLine($"Shader compilation failed: {infoLog}");
            }
        }

        private static void CheckProgramLinkStatus(int program)
        {
            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int status);
            if (status == (int)All.False)
            {
                string infoLog = GL.GetProgramInfoLog(program);
                Console.WriteLine($"Program linking failed: {infoLog}");
            }
        }

        public void Bind()
        {
            GL.UseProgram(ID);
        }

        public static void Unbind()
        {
            GL.UseProgram(0);
        }

        public void Delete()
        {
            GL.DeleteProgram(ID);
        }

        private const int UniformNotFound = -1;

        private int GetUniformLocation(string name)
        {
            int location = GL.GetUniformLocation(ID, name);
            if (location == UniformNotFound)
            {
                Console.WriteLine($"Warning: Uniform '{name}' not found or not used in shader.");
            }
            return location;
        }

        public void SetUniform(string name, Vector3 value)
        {
            int location = GetUniformLocation(name);
            if (location != UniformNotFound)
            {
                GL.Uniform3(location, value);
            }
        }
        public void SetUniform(string name, float value)
        {
            int location = GetUniformLocation(name);
            if (location != UniformNotFound)
            {
                GL.Uniform1(location, value);
            }
        }

        public static string LoadShaderSource(string filePath)
        {
            string shaderSource = "";

            try
            {
                var assemblyDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location) ?? throw new InvalidOperationException("The engine's assembly has no folder on disk.");
                var shaderPath = Path.Combine(assemblyDir, "Shaders", filePath);
                using (StreamReader reader = new StreamReader(shaderPath))
                {
                    shaderSource = reader.ReadToEnd();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Console.WriteLine("Failed to load shader source file: " + e.Message);
            }

            return shaderSource;
        }
    }
}
