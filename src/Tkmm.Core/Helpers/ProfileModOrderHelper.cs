using TkSharp.Core.Models;

namespace Tkmm.Core.Helpers;

/// <summary>
/// Batches profile mod-order edits so each move or insertion shifts rows cleanly (never swapping),
/// keeps selection pinned without bouncing to row 0, and emits a single <see cref="TkProfile.StateChanged"/>
/// notification instead of 4+ separate saves and dirty-state refreshes.
/// </summary>
public static class ProfileModOrderHelper
{
    private static int _batchDepth;

    public static bool IsBatching => Volatile.Read(ref _batchDepth) > 0;

    public static TkProfileMod? MoveUp(TkProfile? profile) => MoveBy(profile, profile?.Selected, -1);

    public static TkProfileMod? MoveDown(TkProfile? profile) => MoveBy(profile, profile?.Selected, 1);

    public static TkProfileMod? MoveToTop(TkProfile? profile) => MoveTo(profile, profile?.Selected, 0);

    public static TkProfileMod? MoveToBottom(TkProfile? profile)
        => profile is null ? null : MoveTo(profile, profile.Selected, profile.Mods.Count - 1);

    public static TkProfileMod? MoveBy(TkProfile? profile, TkProfileMod? target, int delta)
    {
        if (profile is null || target is null) {
            return target;
        }

        int currentIndex = profile.Mods.IndexOf(target);
        if (currentIndex < 0) {
            return target;
        }

        int targetIndex = currentIndex + delta;
        if (targetIndex < 0 || targetIndex >= profile.Mods.Count) {
            return target;
        }

        return MoveTo(profile, target, targetIndex);
    }

    public static TkProfileMod? MoveTo(TkProfile? profile, TkProfileMod? target, int targetIndex)
    {
        if (profile is null || target is null || profile.Mods.Count == 0) {
            return target;
        }

        int currentIndex = profile.Mods.IndexOf(target);
        if (currentIndex < 0) {
            return target;
        }

        targetIndex = Math.Clamp(targetIndex, 0, profile.Mods.Count - 1);
        if (currentIndex == targetIndex) {
            if (!ReferenceEquals(profile.Selected, target)) {
                profile.Selected = target;
            }
            return target;
        }

        bool wasSelected = ReferenceEquals(profile.Selected, target);

        Interlocked.Increment(ref _batchDepth);
        try {
            profile.Mods.Move(currentIndex, targetIndex);
            if (!ReferenceEquals(profile.Selected, target)) {
                profile.Selected = target;
            }
            else if (!wasSelected) {
                profile.RebaseOptions(target);
            }
        }
        finally {
            Interlocked.Decrement(ref _batchDepth);
        }

        if (!IsBatching) {
            TkProfile.OnStateChanged();
        }

        return target;
    }

    public static TkProfileMod InsertModAt(TkProfile profile, TkProfileMod target, int insertIndex)
    {
        var existing = profile.Mods.FirstOrDefault(x => x.Equals(target));
        if (existing is not null) {
            int currentIndex = profile.Mods.IndexOf(existing);
            int destIndex = insertIndex > currentIndex ? insertIndex - 1 : insertIndex;
            return MoveTo(profile, existing, Math.Clamp(destIndex, 0, Math.Max(0, profile.Mods.Count - 1))) ?? existing;
        }

        insertIndex = Math.Clamp(insertIndex, 0, profile.Mods.Count);
        Interlocked.Increment(ref _batchDepth);
        try {
            profile.Mods.Insert(insertIndex, target);
            profile.Selected = target;
        }
        finally {
            Interlocked.Decrement(ref _batchDepth);
        }

        if (!IsBatching) {
            TkProfile.OnStateChanged();
        }

        return target;
    }
}
