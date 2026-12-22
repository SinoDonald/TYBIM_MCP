// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
using System;
using System.Collections.Generic;
using System.Linq;
using G = Tybim.Private.AutoBuild.WallRegionGeometry;

internal static class Program
{
    private static G.Segment Line(double x, double y, double a, double b) => new G.Segment(new G.Point(x,y), new G.Point(a,b));
    private static List<G.Segment> Rectangle(double x, double y, double length, double thickness) => new List<G.Segment> {
        Line(x,y,x+length,y), Line(x+length,y,x+length,y+thickness), Line(x+length,y+thickness,x,y+thickness), Line(x,y+thickness,x,y) };
    private static void Assert(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS: " + message); }
    private static void Main()
    {
        var rectangle = Rectangle(0,0,10,.5);
        var result = G.Build(rectangle, .001, 1);
        Assert(result.Boundaries.Count == 1 && result.CenterLines.Count == 1, "closed double-line rectangle yields one wall axis");
        Assert(Math.Abs(result.CenterLines[0].Length - 10) < .01, "axis preserves wall length");
        Assert(Math.Abs(result.CenterLines[0].A.Y - .25) < .01, "axis lies midway between wall faces");
        Assert(G.Build(rectangle.Take(2), .001, 1).CenterLines.Count == 0, "open contour cannot create a wall");
        Assert(G.Build(Rectangle(0,0,10,3), .001, 1).CenterLines.Count == 0, "oversized wall thickness is rejected");
        var angle=Math.PI/5;
        Func<G.Point,G.Point> rotate=p=>new G.Point(p.X*Math.Cos(angle)-p.Y*Math.Sin(angle), p.X*Math.Sin(angle)+p.Y*Math.Cos(angle));
        var rotated = rectangle.Select(s => new G.Segment(rotate(s.A),rotate(s.B)));
        Assert(G.Build(rotated,.001,1).CenterLines.Count == 1, "rotated closed double-line region remains supported");
        Assert(G.IsOpeningLayer("A_DOOR") && G.IsOpeningLayer("窗框") && !G.IsOpeningLayer("A_WALL"), "opening layer classification");
        var separated=Rectangle(0,0,4,.5).Concat(Rectangle(6,0,4,.5)).ToList();
        Assert(G.BuildWithOpenings(separated,Array.Empty<G.Segment>(),.001,1).CenterLines.Count == 2, "unproven gaps do not join walls");
        var opening=Rectangle(4,0,2,.5);
        var joined=G.BuildWithOpenings(separated,opening,.001,1);
        Assert(joined.JoinedOpenings > 0 && joined.CenterLines.Count == 1, "door opening geometry reconnects matching wall sections");
        var columnLines=Rectangle(0,0,2,2).Concat(Rectangle(10,0,2,2)).Concat(Rectangle(20,0,2,2))
            .Select(s=>new KeyValuePair<string,G.Segment>("S-COL",s)).ToList();
        var columns=Tybim.Private.AutoBuild.StructureDetector.FindColumns(columnLines,Array.Empty<KeyValuePair<string,Tuple<G.Point,double>>>(),.001);
        Assert(columns.Single().Recommended && columns.Single().Columns.Count==3,"repeated structural column outlines are recognized");
        Assert(Math.Abs(columns[0].Columns[0].B-2)<.001,"column width is preserved in internal units");
        var circles=new[]{new KeyValuePair<string,Tuple<G.Point,double>>("S-COL",Tuple.Create(new G.Point(0,0),1.0))};
        var round=Tybim.Private.AutoBuild.StructureDetector.FindColumns(Array.Empty<KeyValuePair<string,G.Segment>>(),circles,.001);
        Assert(round[0].Columns.Count==1 && round[0].Columns[0].Round,"round column diameter is recognized");
        Assert(Tybim.Private.AutoBuild.StructureDetector.Distinct(columns[0].Columns.Concat(columns[0].Columns),.001).Count==3,"overlapping duplicate column contours are deduplicated");
        Assert(Tybim.Private.AutoBuild.StructureDetector.LooksLikeBeamLayer("0S-B") && !Tybim.Private.AutoBuild.StructureDetector.LooksLikeBeamLayer("1S-BN"),"beam layer excludes annotation layer");
        var beamLines=new[]{Line(0,0,20,0),Line(0,1.5,20,1.5)}.Select(s=>new KeyValuePair<string,G.Segment>("S-BEAM",s));
        var texts=new List<Tybim.Private.AutoBuild.StructureDetector.CadText>{new Tybim.Private.AutoBuild.StructureDetector.CadText{Position=new G.Point(10,.75),Text="B23(50X70)",Angle=0,Height=.5}};
        var beams=Tybim.Private.AutoBuild.StructureDetector.FindBeams(beamLines,texts,.001);
        Assert(beams.Count==1 && Math.Abs(beams[0].Width-1.5)<.001,"parallel beam faces yield one centerline and width");
        Assert(Math.Abs(beams[0].Depth-700/304.8)<.001 && Math.Abs(beams[0].LabelWidth-500/304.8)<.001,"RC beam label converts cm to feet exactly once");
        texts[0].Text="H500X200";
        var steel=Tybim.Private.AutoBuild.StructureDetector.FindBeams(beamLines,texts,.001);
        Assert(steel.Count==1 && steel[0].Steel && Math.Abs(steel[0].Depth-500/304.8)<.001,"steel beam label uses mm");
        var tooWide=Tybim.Private.AutoBuild.StructureDetector.FindBeams(new[]{Line(0,0,20,0),Line(0,10,20,10)}.Select(s=>new KeyValuePair<string,G.Segment>("S-BEAM",s)),texts,.001);
        Assert(tooWide.Count==0,"beam faces outside supported spacing do not create beams");
        var defaults=new Tybim.Private.AutoBuild.Models.CadWallCreationInfo();
        Assert(!defaults.AnyOpenings && !defaults.PlaceColumns && !defaults.PlaceFloors,"native default wall request creates walls only");
        Assert(!Tybim.Private.AutoBuild.OpeningSelection.Includes(Tybim.Private.AutoBuild.OpeningDetector.Kind.Door,false,false),"no door without explicit opt-in");
        Assert(!Tybim.Private.AutoBuild.OpeningSelection.Includes(Tybim.Private.AutoBuild.OpeningDetector.Kind.Window,false,false),"no window without explicit opt-in");
        Assert(Tybim.Private.AutoBuild.OpeningSelection.Includes(Tybim.Private.AutoBuild.OpeningDetector.Kind.Door,true,false) && !Tybim.Private.AutoBuild.OpeningSelection.Includes(Tybim.Private.AutoBuild.OpeningDetector.Kind.Window,true,false),"door-only request excludes windows");
        Assert(Tybim.Private.AutoBuild.OpeningSelection.Includes(Tybim.Private.AutoBuild.OpeningDetector.Kind.Window,false,true) && !Tybim.Private.AutoBuild.OpeningSelection.Includes(Tybim.Private.AutoBuild.OpeningDetector.Kind.DoubleDoor,false,true),"window-only request excludes doors");
        Assert(Tybim.Private.AutoBuild.OpeningSelection.Includes(Tybim.Private.AutoBuild.OpeningDetector.Kind.Window,false,false,true),"explicit legacy both-openings flag remains compatible");
        var openFaces=new[]{Line(0,0,20,0),Line(0,.5,20,.5)}.Select(s=>new KeyValuePair<string,G.Segment>("A-WALL",s)).ToList();
        var paired=Tybim.Private.AutoBuild.WallPairBuilder.Build(openFaces,1500/304.8,.001);
        Assert(paired.Walls.Count==1,"open parallel CAD faces create a wall without a closed outline");
        Assert(Math.Abs(paired.Walls[0].Thickness-.5)<.001 && Math.Abs(paired.Walls[0].Axis.A.Y-.25)<.001,"paired wall thickness and midpoint come from CAD coordinates");
        var duplicates=Tybim.Private.AutoBuild.WallPairBuilder.Build(openFaces.Concat(openFaces.Select(p=>new KeyValuePair<string,G.Segment>("A-WALL-COPY",p.Value))),1500/304.8,.001);
        Assert(duplicates.Walls.Count==1,"overlapping CAD wall layers do not duplicate walls");
        var shortBox=Rectangle(0,0,2,.5).Select(s=>new KeyValuePair<string,G.Segment>("EQUIP",s));
        Assert(Tybim.Private.AutoBuild.WallPairBuilder.Build(shortBox,1500/304.8,.001).Walls.Count==0,"isolated small equipment box is excluded from walls");
        var hatch=Enumerable.Range(0,8).Select(i=>new KeyValuePair<string,G.Segment>("HATCH",Line(0,i*.75,20,i*.75)));
        var hatchResult=Tybim.Private.AutoBuild.WallPairBuilder.Build(hatch,1500/304.8,.001);
        Assert(hatchResult.Walls.Count==0 && hatchResult.Patterns>0,"repeated hatch or stair lines are rejected as wall faces");
        var symbol=Rectangle(0,0,10,.5).Concat(new[]{Line(0,0,10,.5)}).Select(s=>new KeyValuePair<string,G.Segment>("SYMBOL",s));
        var symbolResult=Tybim.Private.AutoBuild.WallPairBuilder.Build(symbol,1500/304.8,.001);
        Assert(symbolResult.Walls.Count==0 && symbolResult.Symbols>0,"diagonal symbol frame is not a wall");
        Assert(Tybim.Private.AutoBuild.WallLayerDetector.LooksLikeNonWall("S-BEAM") && !Tybim.Private.AutoBuild.WallLayerDetector.LooksLikeNonWall("A-WALL"),"wall layer recommendation excludes structural beam layers");
    }
}
