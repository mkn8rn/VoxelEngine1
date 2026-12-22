using System;
using System.Collections.Generic;
using System.Globalization;
using MVoxelEngine1.Infrastructure.Models;

namespace MVoxelEngine1.Infrastructure.Flags
{
    internal sealed class FlagDescriptor
    {
        public string Name { get; }

        private readonly Func<ProgramFlags, string, bool> _apply;
        public FlagDescriptor(string name, Func<ProgramFlags, string, bool> apply)
        {
            Name = name;
            _apply = apply;
        }

        public bool Apply(ProgramFlags flags, string value) => _apply(flags, value);
    }
}
