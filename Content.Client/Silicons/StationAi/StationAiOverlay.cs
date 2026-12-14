using System.Numerics;
using Content.Client.Graphics;
using Content.Shared.CCVar;
using Content.Shared.Silicons.StationAi;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client.Silicons.StationAi;

public sealed partial class StationAiOverlay : Overlay
{
    private static readonly ProtoId<ShaderPrototype> CameraStaticShader = "CameraStatic";
    private static readonly ProtoId<ShaderPrototype> CameraStaticAccessibleShader = "CameraStaticAccessible";
    private static readonly ProtoId<ShaderPrototype> StencilMaskShader = "StencilMask";
    private static readonly ProtoId<ShaderPrototype> StencilDrawShader = "StencilDraw";

    [Dependency] private IClyde _clyde = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IEntityManager _entManager = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private IPrototypeManager _proto = default!;

    public override OverlaySpace Space => OverlaySpace.WorldSpace;

    // Visible tiles are cached per viewport and grid. //adt-tweak
    private readonly OverlayResourceCache<CachedResources> _resources = new();

    private ProtoId<ShaderPrototype> _activeShader = CameraStaticShader;
    private float _updateRate = 1f / 30f;
    // The accumulator moved to CachedResources. //adt-tweak

    public StationAiOverlay()
    {
        IoCManager.InjectDependencies(this);
        _cfg.OnValueChanged(CCVars.DisableAiStatic, OnAiStaticChanged, invokeImmediately: true);

    }

    private void OnAiStaticChanged(bool toggle)
    {
        _activeShader = toggle ? CameraStaticAccessibleShader : CameraStaticShader;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var res = _resources.GetForViewport(args.Viewport, static _ => new CachedResources());

        if (res.StencilTexture?.Texture.Size != args.Viewport.Size)
        {
            res.StaticTexture?.Dispose();
            res.StencilTexture?.Dispose();
            res.StencilTexture = _clyde.CreateRenderTarget(args.Viewport.Size, new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb), name: "station-ai-stencil");
            res.StaticTexture = _clyde.CreateRenderTarget(args.Viewport.Size,
                new RenderTargetFormatParameters(RenderTargetColorFormat.Rgba8Srgb),
                name: "station-ai-static");
        }

        var worldHandle = args.WorldHandle;

        var worldBounds = args.WorldBounds;

        var playerEnt = _player.LocalEntity;
        //adt-tweak-start
        var visionNetwork = default(string?);
        if (playerEnt is { } player &&
            _entManager.TryGetComponent(player, out StationAiOverlayComponent? overlayComp))
        {
            visionNetwork = overlayComp.VisionNetwork;
        }

        var invMatrix = args.Viewport.GetWorldToLocalMatrix();
        // Each station fragment has its own local tile coordinates and transform.
        res.Accumulator -= (float) _timing.FrameTime.TotalSeconds;
        if (res.Accumulator <= 0f)
        {
            res.Accumulator = MathF.Max(0f, res.Accumulator + _updateRate);
            res.Grids.Clear();
            if (playerEnt is { } viewer)
                _entManager.System<SharedStationAiSystem>().GetVisionGrids(viewer, args.WorldAABB, ref res.Grids);

            var vision = _entManager.System<StationAiVisionSystem>();
            for (var i = 0; i < res.Grids.Count; i++)
            {
                if (i == res.VisibleTiles.Count)
                    res.VisibleTiles.Add(new HashSet<Vector2i>());

                var tiles = res.VisibleTiles[i];
                tiles.Clear();
                var (uid, grid) = res.Grids[i];
                if (_entManager.TryGetComponent(uid, out BroadphaseComponent? broadphase))
                    vision.GetView((uid, broadphase, grid), worldBounds, tiles, visionNetwork: visionNetwork);
            }
        }

        var lookups = _entManager.System<EntityLookupSystem>();
        var xforms = _entManager.System<SharedTransformSystem>();
        worldHandle.RenderInRenderTarget(res.StencilTexture!, () =>
        {
            for (var i = 0; i < res.Grids.Count; i++)
            {
                var (uid, grid) = res.Grids[i];
                if (res.VisibleTiles[i].Count == 0 || _entManager.Deleted(uid))
                    continue;

                worldHandle.SetTransform(xforms.GetWorldMatrix(uid) * invMatrix);
                foreach (var tile in res.VisibleTiles[i])
                    worldHandle.DrawRect(lookups.GetLocalBounds(tile, grid.TileSize), Color.White);
            }
        }, Color.Transparent);

        worldHandle.RenderInRenderTarget(res.StaticTexture!, () =>
        {
            worldHandle.SetTransform(invMatrix);
            worldHandle.UseShader(_proto.Index(_activeShader).Instance());
            worldHandle.DrawRect(worldBounds, Color.White);
        }, Color.Black);
        //adt-tweak-end

        // Use the lighting as a mask
        worldHandle.UseShader(_proto.Index(StencilMaskShader).Instance());
        worldHandle.DrawTextureRect(res.StencilTexture!.Texture, worldBounds);

        // Draw the static
        worldHandle.UseShader(_proto.Index(StencilDrawShader).Instance());
        worldHandle.DrawTextureRect(res.StaticTexture!.Texture, worldBounds);

        worldHandle.SetTransform(Matrix3x2.Identity);
        worldHandle.UseShader(null);

    }

    protected override void DisposeBehavior()
    {
        _resources.Dispose();

        base.DisposeBehavior();
    }

    private sealed class CachedResources : IDisposable
    {
        //adt-tweak-start
        public List<Entity<MapGridComponent>> Grids = new();
        public readonly List<HashSet<Vector2i>> VisibleTiles = new();
        public float Accumulator;
        //adt-tweak-end
        public IRenderTexture? StaticTexture;
        public IRenderTexture? StencilTexture;

        public void Dispose()
        {
            StaticTexture?.Dispose();
            StencilTexture?.Dispose();
        }
    }
}
