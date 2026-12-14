using Content.Shared.Station.Components;
using Content.Shared.StationAi;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Shared.Silicons.StationAi;

public abstract partial class SharedStationAiSystem
{
    // Split fragments keep their station. A standalone AI platform (e.g. on Dev)
    // has no membership, so only link it when the map has one unambiguous station.
    private EntityUid? GetAiStation(EntityUid coreGrid, MapId map)
    {
        if (TryComp<StationMemberComponent>(coreGrid, out var member))
            return member.Station.IsValid() ? member.Station : null;

        EntityUid? station = null;
        var members = EntityQueryEnumerator<StationMemberComponent, TransformComponent>();
        while (members.MoveNext(out var candidate, out var xform))
        {
            if (xform.MapID != map || !candidate.Station.IsValid())
                continue;

            if (station != null && station != candidate.Station)
                return null;

            station = candidate.Station;
        }

        return station;
    }

    /// <summary>
    /// Only the core can be on a standalone platform, not the remote device.
    /// </summary>
    public bool CanAccessAiGrid(EntityUid? coreGrid, EntityUid? targetGrid)
    {
        if (coreGrid is not { } source || targetGrid is not { } target)
            return false;

        if (source == target)
            return true;

        var map = Transform(source).MapID;
        return map != MapId.Nullspace && Transform(target).MapID == map &&
            IsAiGrid(source, target, GetAiStation(source, map));
    }

    private bool IsAiGrid(EntityUid source, EntityUid target, EntityUid? station)
    {
        return source == target || (station != null &&
            TryComp<StationMemberComponent>(target, out var member) && member.Station == station);
    }

    /// <summary>
    /// Collect camera grids in the viewport, even when the eye is over the gap between fragments.
    /// </summary>
    public void GetVisionGrids(EntityUid player, Box2 bounds, ref List<Entity<MapGridComponent>> grids)
    {
        grids.Clear();
        var xform = Transform(player);
        var source = xform.GridUid;

        // Other users of the overlay (e.g. xenobiology consoles) only see the eye's grid.
        if (!HasComp<StationAiHeldComponent>(player))
        {
            if (TryComp<EyeComponent>(player, out var eye) &&
                TryComp<TransformComponent>(eye.Target, out var target))
                source = target.GridUid ?? source;

            if (_gridQuery.TryComp(source, out var grid))
                grids.Add((source.Value, grid));

            return;
        }

        if (source == null || xform.MapID == MapId.Nullspace)
            return;

        var station = GetAiStation(source.Value, xform.MapID);
        Maps.FindGridsIntersecting(xform.MapID, bounds, ref grids, approx: true);
        for (var i = grids.Count - 1; i >= 0; i--)
        {
            if (!IsAiGrid(source.Value, grids[i].Owner, station))
                grids.RemoveAt(i);
        }
    }

    public void SetVisionNetwork(Entity<StationAiVisionComponent> ent, string? visionNetwork)
    {
        ent.Comp.VisionNetwork = visionNetwork;
        Dirty(ent.Owner, ent.Comp);
    }
}