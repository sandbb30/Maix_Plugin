using Rhino;
using Rhino.Commands;
using RhinoAIStudioDock.Mcp;

namespace RhinoAIStudioDock
{
    /// <summary>MAIXMcp: start MAI-X's Rhino MCP server for this document.</summary>
    public sealed class MaixMcpCommand : Command
    {
        public override string EnglishName => "MAIXMcp";

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            MaixMcpServer.StartFor(doc);
            RhinoApp.WriteLine("MAI-X connected");
            return Result.Success;
        }
    }
}
