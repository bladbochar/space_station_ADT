using System.Collections.Generic;
using System.Numerics;
using Content.Server.Station.Systems;
using Content.Shared.Interaction;
using Content.Shared.Silicons.StationAi;
using Content.Shared.Station.Components;
using Content.Shared.StationAi;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;

namespace Content.IntegrationTests.Tests.ADT;

[TestFixture]
public sealed class StationAiSplitTest
{
    [Test]
    public async Task IsolatedCoreSeesStationCamerasOnClient()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true });
        var (server, client) = pair;
        var map = await pair.CreateTestMap();
        EntityUid brain = default;
        EntityUid camera = default;
        EntityUid platform = default;

        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var stations = server.System<StationSystem>();
            var station = em.Spawn(null, map.MapCoords);
            em.AddComponent<StationDataComponent>(station);
            stations.AddGridToStation(station, map.Grid);
            camera = em.SpawnAttachedTo("SurveillanceCameraGeneral", new EntityCoordinates(map.Grid, 0.5f, 0.5f));
            em.AddComponent<StationAiWhitelistComponent>(camera);

            // Like Dev's solar platform, this grid was never a station member.
            var detached = maps.CreateGridEntity(map.MapId);
            platform = detached.Owner;
            server.System<SharedTransformSystem>().SetWorldPosition(platform, new Vector2(-10, 0));
            maps.SetTile(detached, Vector2i.Zero, map.Tile.Tile);
            var core = em.SpawnAttachedTo("PlayerStationAiEmpty", new EntityCoordinates(platform, 0.5f, 0.5f));
            brain = em.SpawnInContainerOrDrop("StationAiBrain", core, StationAiCoreComponent.Container, out var inserted);
            Assert.That(inserted, Is.True);
            Assert.That(stations.GetOwningStation(brain), Is.Null);
        });

        await pair.RunTicksSync(10);
        var viewer = pair.ToClientUid(brain);
        var clientPlatform = pair.ToClientUid(platform);
        await client.WaitAssertion(() =>
        {
            var em = client.EntMan;
            Assert.That(em.HasComponent<StationAiHeldComponent>(viewer), Is.True);
            var bounds = new Box2(-13, -3, 4, 3);
            var grids = new List<Entity<MapGridComponent>>();
            client.System<SharedStationAiSystem>().GetVisionGrids(viewer, bounds, ref grids);
            Assert.That(grids.Exists(g => g.Owner == clientPlatform), Is.True, "Core missing");
            Assert.That(grids.Exists(g => g.Owner == map.CGridUid), Is.True, "Station missing from client view");

            var grid = em.GetComponent<MapGridComponent>(map.CGridUid);
            var broadphase = em.GetComponent<BroadphaseComponent>(map.CGridUid);
            var tiles = new HashSet<Vector2i>();
            client.System<StationAiVisionSystem>().GetView((map.CGridUid, broadphase, grid), new Box2Rotated(bounds), tiles);
            Assert.That(tiles, Does.Contain(Vector2i.Zero), "Station camera tile hidden");
        });

        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var range = new InRangeOverrideEvent(brain, camera);
            em.EventBus.RaiseLocalEvent(brain, ref range);
            Assert.That(range.InRange, Is.True, "Station camera interaction");

            var other = em.Spawn(null, map.MapCoords);
            em.AddComponent<StationDataComponent>(other);
            var maps = server.System<SharedMapSystem>();
            var otherGrid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(otherGrid, Vector2i.Zero, map.Tile.Tile);
            server.System<StationSystem>().AddGridToStation(other, otherGrid);
            var system = server.System<SharedStationAiSystem>();
            Assert.That(system.CanAccessAiGrid(platform, map.Grid.Owner), Is.False, "Ambiguous station");
            Assert.That(system.CanAccessAiGrid(platform, otherGrid.Owner), Is.False);
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task CameraAccessSurvivesGridSplit()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();

        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var maps = server.System<SharedMapSystem>();
            var stations = server.System<StationSystem>();
            var aiSystem = server.System<SharedStationAiSystem>();
            var station = em.Spawn(null, map.MapCoords);
            em.AddComponent<StationDataComponent>(station);
            stations.AddGridToStation(station, map.Grid);
            for (var x = 1; x <= 3; x++)
                maps.SetTile(map.Grid, new Vector2i(x, 0), map.Tile.Tile);

            var ai = em.SpawnAttachedTo(null, new EntityCoordinates(map.Grid, 3.5f, 0.5f));
            em.AddComponent<StationAiHeldComponent>(ai);
            em.AddComponent<StationAiOverlayComponent>(ai);
            var device = em.SpawnAttachedTo(null, new EntityCoordinates(map.Grid, 0.5f, 0.5f));
            em.AddComponent<StationAiWhitelistComponent>(device);
            var camera = em.AddComponent<StationAiVisionComponent>(device);
            var actor = em.GetComponent<TransformComponent>(ai);
            var target = em.GetComponent<TransformComponent>(device);

            void CheckAccess(bool expected)
            {
                var range = new InRangeOverrideEvent(ai, device);
                em.EventBus.RaiseLocalEvent(ai, ref range);
                Assert.That(range.Handled, Is.True);
                Assert.That(range.InRange, Is.EqualTo(expected), "Camera interaction");

                var ui = new BoundUserInterfaceCheckRangeEvent((device, target), AiUi.Key,
                    new InterfaceData("StationAiBoundUserInterface"), (ai, actor));
                em.EventBus.RaiseLocalEvent(device, ref ui);
                Assert.That(ui.Result, Is.EqualTo(expected
                    ? BoundUserInterfaceRangeResult.Pass
                    : BoundUserInterfaceRangeResult.Fail), "Device UI");
            }

            CheckAccess(true);
            // Remove the bridge: the AI ends up on the smaller fragment.
            maps.SetTile(map.Grid, new Vector2i(2, 0), Tile.Empty);
            Assert.That(actor.GridUid, Is.Not.Null.And.Not.EqualTo(target.GridUid));
            Assert.That(stations.GetOwningStation(ai), Is.EqualTo(station));
            CheckAccess(true);

            var grids = new List<Entity<MapGridComponent>>();
            var bounds = new Box2(-1, -1, 5, 2);
            aiSystem.GetVisionGrids(ai, bounds, ref grids);
            Assert.That(grids, Has.Count.EqualTo(2));
            var vision = server.System<StationAiVisionSystem>();
            var tiles = new HashSet<Vector2i>();
            var broadphase = em.GetComponent<BroadphaseComponent>(map.Grid);
            vision.GetView((map.Grid.Owner, broadphase, map.Grid.Comp), new Box2Rotated(bounds, Angle.Zero), tiles);
            Assert.That(tiles, Does.Contain(Vector2i.Zero));

            server.System<SharedTransformSystem>().SetWorldPosition(map.Grid.Owner, new Vector2(30, 20));
            CheckAccess(true);
            aiSystem.SetVisionNetwork((device, camera), "AreaXenobio");
            CheckAccess(false);
            aiSystem.SetVisionNetwork((device, camera), null);
            aiSystem.SetVisionEnabled((device, camera), false);
            CheckAccess(false);
            aiSystem.SetVisionEnabled((device, camera), true);
            stations.RemoveGridFromStation(station, map.Grid);
            CheckAccess(false);
            var otherStation = em.Spawn(null, map.MapCoords);
            em.AddComponent<StationDataComponent>(otherStation);
            stations.AddGridToStation(otherStation, map.Grid);
            aiSystem.GetVisionGrids(ai, new Box2(-1, -1, 35, 25), ref grids);
            Assert.That(grids, Has.Count.EqualTo(1));
            CheckAccess(false);

            em.DeleteEntity(otherStation);
            em.DeleteEntity(station);
        });

        await pair.CleanReturnAsync();
    }
}
