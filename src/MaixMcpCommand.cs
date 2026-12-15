using Rhino;
using Rhino.Commands;
using RhinoAIStudioDock.Mcp;

namespace RhinoAIStudioDock
{
    /// <summary>MAIXMcp: start MAI-X's Rhino MCP server for this document and print its URL.</summary>
    public sealed class MaixMcpCommand : Command
    {
        public override string EnglishName => "MAIXMcp";

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            int port = MaixMcpServer.StartFor(doc);
            RhinoApp.WriteLine("MAI-X MCP server: http://localhost:" + port + "/mcp");
            RhinoApp.WriteLine("Use this URL in VS Code / Claude Code as an HTTP MCP server.");
            return Result.Success;
        }
    }
}
