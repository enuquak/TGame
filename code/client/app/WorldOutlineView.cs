using System.Text.Json.Nodes;

namespace TGame.Client;

public sealed record BlockOutline(long Id, long MinX, long MinY, long MaxX, long MaxY, string Host, long Epoch);

public sealed record WorldOutlineView(long Revision, long CurrentBlock, IReadOnlyList<BlockOutline> Blocks)
{
    internal static WorldOutlineView Read(JsonObject reply, Admission visit)
    {
        if (Wire.Text(reply, "sceneId") != visit.SceneId || Wire.Text(reply, "version") != visit.Version)
        {
            throw new InvalidDataException("分块回执与入场版本不一致。");
        }

        static long Number(JsonNode? node, string key) => node?[key]?.GetValue<long>() ?? throw Wire.Missing(key);
        var current = Number(reply, "currentBlock");
        var rows = reply["blocks"]?.AsArray() ?? throw Wire.Missing("blocks");
        var blocks = new List<BlockOutline>(rows.Count);
        foreach (var row in rows)
        {
            var block = new BlockOutline(Number(row, "id"), Number(row, "minX"), Number(row, "minY"),
                Number(row, "maxX"), Number(row, "maxY"), Wire.Text(row, "host"), Number(row, "epoch"));
            if (block.MinX >= block.MaxX || block.MinY >= block.MaxY || block.Epoch <= 0)
            {
                throw new InvalidDataException("分块边界或归属代次无效。");
            }
            blocks.Add(block);
        }
        if (!blocks.Any(block => block.Id == current))
        {
            throw Wire.Missing("currentBlock");
        }
        return new WorldOutlineView(Number(reply, "revision"), current, blocks);
    }
}
