using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MVoxelEngine1.Infrastructure.Models;

namespace MVoxelEngine1.Infrastructure.Flags
{
    public static class ConsoleFlags
    {
        public static ProgramFlags consoleFlags { get; private set; } = new ProgramFlags();

        public static void Parse(string[] args) => Parse(args, Console.Out);

        public static void Parse(string[] args, TextWriter messages)
        {
ArgumentNullException.ThrowIfNull(args);
            ArgumentNullException.ThrowIfNull(messages);
            var flags = new ProgramFlags();
            for (int i = 0; i < args.Length; i++)
            {
                var current = args[i];
                if (!current.StartsWith("--",StringComparison.Ordinal))
                {
                    messages.WriteLine($"Argument ignored, options start with --: {current}");
                    continue;
                }
                var name = current.Substring(2); // strip leading dashes
                // Expect a value unless next token is also a flag or missing
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--",StringComparison.Ordinal))
                {
                    var value = args[i + 1];
                    FlagDescriptors.Apply(flags, name, value, messages);
                    i++; // skip value token
                }
                else
                {
                    messages.WriteLine($"Option {name} ignored, it has no value");
                }
            }
            consoleFlags = flags;
        }
    }
}
