using TGame.Business;
using TGame.Server.Engine;

namespace TGame;

internal static class SceneAdmissionLocation
{
    public static bool Matches(SceneAdmission admission, SceneLocation directory, SceneDefinition definition)
    {
        if (definition.Access == DungeonAccess.Private)
        {
            return admission.DirectorySceneId == directory.SceneId &&
                admission.DirectoryEntryId == directory.EntryId &&
                admission.SceneId != directory.SceneId &&
                admission.EntryId != directory.EntryId &&
                IdText.IsValid(admission.SceneId) &&
                IdText.IsValid(admission.EntryId);
        }
        return admission.SceneId == directory.SceneId && admission.EntryId == directory.EntryId;
    }
}
