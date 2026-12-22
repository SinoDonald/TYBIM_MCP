// This directory is ignored by Git. Put TYBIM-only customer features here.
// See docs/source-ownership.md for a complete registration example.
namespace Tybim.Revit.Commands
{
    public sealed partial class CommandRegistry
    {
        partial void RegisterPrivateCommands()
        {
            UpstreamCommand.RegisterExtension("private.get_cad_layers", true, Tybim.Private.AutoBuild.AutoWallCommands.Context);
            UpstreamCommand.RegisterExtension("private.create_walls_from_cad", false, Tybim.Private.AutoBuild.AutoWallCommands.Create);
            UpstreamCommand.RegisterAfterCommit("private.create_walls_from_cad", Tybim.Private.AutoBuild.AutoWallCommands.JoinCreatedWalls);
            UpstreamCommand.RegisterExtension("private.join_walls", false, Tybim.Private.AutoBuild.CadWallJoinCommand.Execute);
            UpstreamCommand.RegisterExtension("private.auto_join", false, Tybim.Private.AutoBuild.AutoJoinCommand.Execute);
            UpstreamCommand.RegisterExtension("private.create_beams_from_cad", false, Tybim.Private.AutoBuild.AutoWallCommands.Beams);
            UpstreamCommand.RegisterExtension("private.create_columns_from_cad", false, Tybim.Private.AutoBuild.AutoWallCommands.Columns);
            UpstreamCommand.RegisterExtension("private.create_floors_from_cad", false, Tybim.Private.AutoBuild.AutoWallCommands.Floors);
            UpstreamCommand.RegisterExtension("private.tutorial_view_info",true,Tybim.Private.Tutorial.ViewInfoCommand.Execute);
        }
    }
}
