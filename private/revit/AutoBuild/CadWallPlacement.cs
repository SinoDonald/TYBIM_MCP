// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using Autodesk.Revit.DB;
namespace Tybim.Private.AutoBuild
{
    internal static class CadWallPlacement
    {
        internal static Wall CreateUnjoined(Document doc, Line axis, ElementId type, ElementId level, double height)
        {
            var wall = Wall.Create(doc,axis,type,level,height,0,false,false);
            // This must happen before changing constraints or regenerating.
            WallUtils.DisallowWallJoinAtEnd(wall,0);
            WallUtils.DisallowWallJoinAtEnd(wall,1);
            return wall;
        }
    }
}
