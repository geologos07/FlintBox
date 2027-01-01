// SPDX-License-Identifier: MPL-2.0
namespace FlintBox;

// Only exact board and firmware pairs can qualify for model-specific commands.
internal sealed partial class GlProfile
{
    internal string Board { get; }
    internal string Firmware { get; }
    internal string Name { get; }
    internal bool Mesh { get; }
    GlProfile(string board, string firmware, string name, bool mesh) =>
        (Board, Firmware, Name, Mesh) = (board, firmware, name, mesh);

    internal static readonly GlProfile Flint = new("glinet,gl-mt6000", "4.11.5", "Flint 2", true);
    internal static readonly GlProfile Beryl = new("glinet,gl-mt3000", "4.11.4", "Beryl AX", true);
    internal static readonly GlProfile Brume = new("glinet,gl-mt2500", "4.7.15", "Brume 2", false);
    static readonly GlProfile[] Profiles = [Flint, Beryl, Brume];

    internal static GlProfile? Identify(string board, string firmware) =>
        Profiles.FirstOrDefault(p => p.Board == board && p.Firmware == firmware);
}
