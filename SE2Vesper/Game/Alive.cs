using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Builders;
using Keen.VRage.DCS.Components;

namespace SE2Vesper.Game;

internal static class Alive
{
    /// <summary>
    /// The entity still exists in this session's scene. Never throws: <see cref="Session.IsEntityInScene"/> throws a
    /// NullReferenceException for an entity that is gone (destroyed, merged, streamed out), and a throw on the
    /// simulation thread costs about 240 ms (the old drone sweep froze the game every 2 s that way).
    /// </summary>
    public static bool InScene(Session? session, Entity? entity)
    {
        if (session is null || entity is null)
            return false;
        try
        {
            return !EntityAllocator.IsStub(entity) && session.IsEntityInScene(entity);
        }
        catch (NullReferenceException)
        {
            return false;
        }
    }
}
