// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
namespace Tybim.Private.AutoBuild
{
    internal static class OpeningSelection
    {
        internal static bool Includes(OpeningDetector.Kind kind, bool doors, bool windows, bool legacyBoth = false)
        {
            if (kind == OpeningDetector.Kind.Window) return windows || legacyBoth;
            if (kind == OpeningDetector.Kind.Door || kind == OpeningDetector.Kind.DoubleDoor || kind == OpeningDetector.Kind.SlidingDoor) return doors || legacyBoth;
            // Unknown candidates are diagnostics only; the placer never creates them.
            return kind == OpeningDetector.Kind.Unknown && (doors || windows || legacyBoth);
        }
    }
}
