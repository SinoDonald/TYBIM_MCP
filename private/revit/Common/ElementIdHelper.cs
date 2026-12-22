// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using Autodesk.Revit.DB;
namespace Tybim.Private.Common
{
    internal static class ElementIdHelper
    {
        internal static long ToLong(this ElementId id) => id.Value;
        internal static ElementId FromLong(long value) => new ElementId(value);
    }
}
