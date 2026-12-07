using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

namespace TGame;

public sealed partial record DockOptions(string Scene, GridCell Board, string FrameItem,
    IReadOnlyDictionary<string, int> Materials);

public sealed partial class ServerConfiguration
{
    public DockOptions? Dock { get; }

    private sealed partial class DockDocument
    {
        public string Scene { get; init; } = "";
        public GridCell? Board { get; init; }
        public string FrameItem { get; init; } = "";
        public Dictionary<string, int>? Materials { get; init; }
    }

    private DockOptions ParseDock(DockDocument? document)
    {
        if (document?.Board is not { } board ||
            string.IsNullOrWhiteSpace(document.Scene) ||
            !Scenes.TryGetValue(document.Scene, out var scene) ||
            scene.Kind != SceneKind.World ||
            scene.BlockedCells.Contains(board) ||
            Math.Abs((long)board.X) > SceneSpace.HalfExtent ||
            Math.Abs((long)board.Y) > SceneSpace.HalfExtent)
        {
            throw new InvalidDataException("dock.board must be a reachable cell in a configured World.");
        }
        if (document.Materials is not { Count: > 0 } materials ||
            string.IsNullOrWhiteSpace(document.FrameItem) ||
            !materials.ContainsKey(document.FrameItem))
        {
            throw new InvalidDataException("dock.frameItem must be one of its required materials.");
        }
        foreach (var (item, count) in materials)
        {
            if (count <= 0 || !Items.ContainsKey(item))
            {
                throw new InvalidDataException($"Dock material '{item}' requires a catalog item and positive count.");
            }
        }

        var options = new DockOptions(scene.Name, board, document.FrameItem, new ReadOnlyDictionary<string, int>(materials))
        {
            Deck = Array.AsReadOnly(document.Deck ?? Array.Empty<GridCell>())
        };
        options.ValidateDeck(scene, SceneSpace.HalfExtent);
        return options;
    }
}
