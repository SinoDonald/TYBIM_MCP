// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Tybim.Private.AutoBuild
{
    // Never resize an existing project type or arbitrarily alter finish layers.
    internal sealed class CadWallTypeSelector
    {
        private const double MatchTolerance = 1 / 304.8;
        private readonly Document doc;
        private readonly List<WallType> types;
        private readonly List<string> created;
        private readonly Dictionary<double, WallType> cache = new Dictionary<double, WallType>();

        internal CadWallTypeSelector(Document doc, IEnumerable<WallType> types, List<string> created)
        {
            this.doc = doc;
            this.types = types.Where(t => t.Kind == WallKind.Basic && t.Width > 0).ToList();
            this.created = created;
        }

        internal WallType Select(double width)
        {
            if (double.IsNaN(width) || double.IsInfinity(width) || width <= 0)
                throw new InvalidOperationException("CAD 牆厚無效，未套用任意預設牆厚。");
            // Millimetre precision avoids creating near-identical types from CAD noise.
            double mm = Math.Round(width * 304.8, 0, MidpointRounding.AwayFromZero);
            if (cache.TryGetValue(mm, out var cached)) return cached;
            var ordered = types.OrderBy(t => Math.Abs(t.Width - width)).ThenBy(t => t.Name, StringComparer.Ordinal).ToList();
            var exact = ordered.FirstOrDefault(t => Math.Abs(t.Width - width) <= MatchTolerance);
            if (exact != null) return cache[mm] = exact;

            // Only duplicate a positive-width, single-layer, non-vertical type;
            // preserve the layer's material/function. Multi-layer assemblies remain intact.
            var basis = ordered.FirstOrDefault(CanResize);
            if (basis == null) return cache[mm] = ordered.First(); // caller reports mismatch
            using (var step = new SubTransaction(doc))
            {
                step.Start();
                try
                {
                    string stem = "TYBIM CAD " + mm.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "mm - " + basis.Name;
                    string name = stem;
                    for (int suffix = 2; types.Any(t => t.Name == name); suffix++) name = stem + " (" + suffix + ")";
                    var copy = (WallType)basis.Duplicate(name);
                    var structure = copy.GetCompoundStructure();
                    structure.SetLayerWidth(0, mm / 304.8);
                    copy.SetCompoundStructure(structure);
                    if (Math.Abs(copy.Width - mm / 304.8) > MatchTolerance)
                        throw new InvalidOperationException("複製牆型後厚度不符。");
                    if (step.Commit() != TransactionStatus.Committed) throw new InvalidOperationException("牆型交易未提交。");
                    types.Add(copy);
                    created.Add(copy.Name);
                    return cache[mm] = copy;
                }
                catch
                {
                    if (step.GetStatus() == TransactionStatus.Started) step.RollBack();
                    throw; // do not silently substitute a different width after a type creation error
                }
            }
        }

        private static bool CanResize(WallType type)
        {
            var structure = type.GetCompoundStructure();
            return structure != null && !structure.IsVerticallyCompound && structure.LayerCount == 1 && structure.GetLayerWidth(0) > 0;
        }
    }
}
