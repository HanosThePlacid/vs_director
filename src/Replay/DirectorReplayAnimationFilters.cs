using System.Reflection;
using Vintagestory.API.Common;

namespace VSDirector.Replay;

/// <summary>
/// Mods such as Downed and Dead subscribe to <c>AnimationManager.OnStartAnimation</c>
/// and refuse animations the entity's live state does not allow: Downed only lets
/// "downedprone"/"deathprone" start while the entity's watched attributes say it is
/// downed or dead. Replay ghosts do not carry those attributes, so recorded downed
/// and death poses were refused and the body stood idle. The recording already
/// says which animations ran, so replay starts them with those filters suspended.
/// </summary>
internal static class DirectorReplayAnimationFilters
{
    private static readonly FieldInfo? FilterField = FindFilterField();

    public static T WithoutFilters<T>(IAnimationManager manager, Func<T> start)
    {
        if (FilterField is null || manager is not AnimationManager concrete)
        {
            return start();
        }

        object? saved = FilterField.GetValue(concrete);
        if (saved is null)
        {
            return start();
        }

        FilterField.SetValue(concrete, null);
        try
        {
            return start();
        }
        finally
        {
            FilterField.SetValue(concrete, saved);
        }
    }

    private static FieldInfo? FindFilterField()
    {
        for (Type? type = typeof(AnimationManager); type is not null; type = type.BaseType)
        {
            foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                if (field.FieldType == typeof(StartAnimationDelegate))
                {
                    return field;
                }
            }
        }

        return null;
    }
}
