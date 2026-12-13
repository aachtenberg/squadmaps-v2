// SquadSpatialExtractor — Phase 2: structured spatial extraction.
//
// Loads Squad SDK .umap files via CUE4Parse and writes per-layer JSON files
// matching the schema produced by the (now-superseded) editor-based Python
// extractor in scripts/extraction/export_spatial_from_sdk.py. The schema
// stays compatible so build_v10_site_data.py can consume either source.
//
// Usage:
//   dotnet run                                    -> extract Manicouagan_RAAS_v1 only (default test)
//   dotnet run -- --all                           -> extract every gameplay layer
//   dotnet run -- --layer Manicouagan_RAAS_v2     -> single layer by name
//   dotnet run -- --filter Manicouagan            -> all layers whose name contains the substring
//
// Output goes to <output-dir> (defaults to <content-root>/../Saved/SquadMapsExport/spatial)
// with one <LayerName>.json per layer plus an index.json roll-up.
//
// Squad SDK content root must be specified via:
//   --content-root <path>            (CLI flag, highest precedence)
//   SQUAD_SDK_CONTENT env var        (fallback)
// Example: export SQUAD_SDK_CONTENT=/path/to/Squad
//
// Point this at the directory containing SquadGame.uproject (NOT the Content
// subdir). Squad ships its newer maps — Al_Basrah, BlackCoast, Harju,
// SanxianIslands — as plugins under Squad/Plugins/*/Content/Maps/, so a
// content root of Squad/Content alone misses them. Pointing at Squad/ makes
// CUE4Parse honor the .uproject and discover plugin content automatically.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.Core.i18N;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;

namespace SquadMaps.SpatialExtractor;

// ----------------------------------------------------------------------------
// Record types — JSON-compatible with the editor extractor's output schema.
// ----------------------------------------------------------------------------

public record Vec3(double location_x, double location_y, double location_z);

public record Rot3(double rotation_pitch, double rotation_yaw, double rotation_roll);

public record Main(
    string objectName,
    // UE actor Name — see Cluster.actorName comment. AlBasrah_RAAS_v3
    // ships its team-2 main as ActorLabel="Z-Team2 Main" but actor
    // Name="100-Team2 Main", and the lane initializer's NodeA/NodeB
    // references use the latter.
    string actorName,
    string className,
    double location_x,
    double location_y,
    double location_z);

public record CaptureZoneRecord(
    string objectName,
    string className,
    string? flagName,
    double? sphereRadius,
    double location_x,
    double location_y,
    double location_z);

public record Cluster(
    string objectName,
    // UE actor Name — matches the FPackageIndex refs used by the
    // SQRAASLaneInitializer's AAS Lane Links. For most layers this is
    // identical to objectName/ActorLabel, but Al Basrah RAAS v3 ships
    // clusters where ActorLabel is "A1-..".."A7-.." while the underlying
    // actor names are "01W-..".."05W-..._1". Without this the translator
    // can't reconcile lane refs with cluster keys and the lane line draws
    // a straight main→main with no intermediate stops.
    string actorName,
    string className,
    double? sphereRadius,
    double location_x,
    double location_y,
    double location_z,
    List<CaptureZoneRecord> captureZones);

public record NoDeployZone(
    string name,
    string? type,
    double location_x,
    double location_y,
    double location_z);

public record ProtectionZone(
    string displayName,
    string? teamid,
    double? deployableLockDistance,
    double location_x,
    double location_y,
    double location_z);

public record StagingZone(string name, double location_x, double location_y, double location_z);

public record VehicleSpawnerRecord(
    string name,
    string type,
    string? team,
    int? maxNum,
    double location_x,
    double location_y,
    double location_z,
    double rotation_pitch,
    double rotation_yaw,
    double rotation_roll);

public record DeployableRecord(
    string name,
    string type,
    string? team,
    double location_x,
    double location_y,
    double location_z);

public record Helipad(string name, double location_x, double location_y, double location_z);

public record DestructionCacheRecord(
    string name,
    string className,
    double location_x,
    double location_y,
    double location_z);

public record TeamSpawnEntry(
    string name,
    string className,
    string? team,
    double location_x,
    double location_y,
    double location_z);

public record MapBoundaryRecord(
    string name,
    string className,
    double location_x,
    double location_y,
    double location_z,
    // World-space points of the boundary spline (the playable-area border).
    List<Point2D> points);

public record Point2D(double x, double y);

/// <summary>
/// Map-level data from the layer's SQWorldSettings: which minimap texture
/// the layer shows and the two world-space corners that texture spans.
/// Squad redraws minimaps with a different extent (10.7 did for five
/// maps), so the corners have to come from the same SDK as the image.
/// </summary>
public record WorldSettingsRecord(
    string? mapTexture,
    Point2D? mapTextureCorner0,
    Point2D? mapTextureCorner1,
    double? seaLevel,
    double? heliAltThreshold);

public record LaneLink(string? nodeA, string? nodeB);

public record LaneRecord(string name, string? colorHex, List<LaneLink> links);

public record LaneGraphRecord(List<LaneRecord> lanes);

public record CountsRecord(
    int clusters,
    int orphanCaptureZones,
    int mains,
    int noDeployZones,
    int protectionZones,
    int vehicleSpawners,
    int deployables,
    int helipads,
    int destructionCaches,
    int teamSpawnGroups,
    int teamSpawnPoints,
    bool mapBoundaryFound,
    bool laneGraphFound);

public record LayerData(
    string layerName,
    string levelPath,
    List<Main> mains,
    List<Cluster> clusters,
    List<CaptureZoneRecord> orphanCaptureZones,
    List<NoDeployZone> noDeployZones,
    List<ProtectionZone> protectionZones,
    List<StagingZone> stagingZones,
    List<VehicleSpawnerRecord> vehicleSpawners,
    List<DeployableRecord> deployables,
    List<Helipad> helipads,
    List<DestructionCacheRecord> destructionCaches,
    List<TeamSpawnEntry> teamSpawnGroups,
    List<TeamSpawnEntry> teamSpawnPoints,
    MapBoundaryRecord? mapBoundary,
    WorldSettingsRecord? worldSettings,
    LaneGraphRecord? laneGraph,
    CountsRecord counts);

// ----------------------------------------------------------------------------
// Extractor — pulls structured data out of a loaded UE package.
// ----------------------------------------------------------------------------

public static class LayerExtractor
{
    public static LayerData Extract(IReadOnlyList<UObject> exports, string layerName, string levelPath)
    {

        var mains = exports
            .Where(e => ClassName(e).Contains("CaptureZoneMain", StringComparison.OrdinalIgnoreCase))
            .Select(ExtractMain)
            .ToList();

        var clusterActors = exports
            .Where(e => ClassName(e).Contains("CaptureZoneCluster", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Walk every capture-zone actor and group by parent cluster via the
        // actual UE attachment hierarchy (the capture zone's RootComponent
        // has an AttachParent pointing at the cluster's scene root, whose
        // Outer is the cluster actor).
        // - BP_CaptureZone_C          : RAAS / AAS standard zones
        // - BP_CaptureZoneInvasion_C  : Invasion-specific zones (each lane's
        //                                clusters share the same template
        //                                stub position; the real flag coords
        //                                live on these zone actors).
        var captureZoneClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BP_CaptureZone_C",
            "BP_CaptureZoneInvasion_C",
        };
        var allCaptureZones = exports
            .Where(e => captureZoneClasses.Contains(ClassName(e)))
            .ToList();
        var captureZonesByCluster = new Dictionary<string, List<UObject>>();
        var unparented = new List<UObject>();
        foreach (var cz in allCaptureZones)
        {
            var parentActor = GetAttachParentActor(cz);
            if (parentActor != null && ClassName(parentActor).Contains("CaptureZoneCluster", StringComparison.OrdinalIgnoreCase))
            {
                var key = parentActor.Name;
                if (!captureZonesByCluster.ContainsKey(key))
                    captureZonesByCluster[key] = new List<UObject>();
                captureZonesByCluster[key].Add(cz);
            }
            else
            {
                unparented.Add(cz);
            }
        }

        var clusters = new List<Cluster>();
        foreach (var clusterActor in clusterActors)
        {
            var children = captureZonesByCluster.TryGetValue(clusterActor.Name, out var zones)
                ? zones.Select(ExtractCaptureZone).ToList()
                : new List<CaptureZoneRecord>();
            clusters.Add(ExtractCluster(clusterActor, children));
        }

        // Orphans = capture zones with no cluster parent (e.g. AAS layers
        // where capture zones are top-level actors)
        var orphanCaptureZones = unparented
            .Select(ExtractCaptureZone)
            .ToList();

        var noDeployZones = exports
            .Where(e => ClassName(e).Contains("NoDeployZone", StringComparison.OrdinalIgnoreCase))
            .Select(ExtractNoDeployZone)
            .ToList();

        var protectionZones = exports
            .Where(e => ClassName(e).Contains("ProtectionZone", StringComparison.OrdinalIgnoreCase))
            .Select(ExtractProtectionZone)
            .ToList();

        var stagingZones = exports
            .Where(e => ClassName(e).Contains("StagingZone", StringComparison.OrdinalIgnoreCase))
            .Select(e => new StagingZone(GetActorLabel(e), GetLocation(e).X, GetLocation(e).Y, GetLocation(e).Z))
            .ToList();

        var vehicleSpawners = exports
            .Where(e => ClassName(e).Contains("VehicleSpawner", StringComparison.OrdinalIgnoreCase)
                     && !ClassName(e).Contains("Deployable", StringComparison.OrdinalIgnoreCase))
            .Select(ExtractVehicleSpawner)
            .ToList();

        var deployables = exports
            .Where(e => ClassName(e).Contains("DeployableSpawner", StringComparison.OrdinalIgnoreCase)
                     || ClassName(e).Contains("BP_Deployable", StringComparison.OrdinalIgnoreCase))
            .Select(ExtractDeployable)
            .ToList();

        var helipads = exports
            .Where(e => ClassName(e).Contains("Helipad", StringComparison.OrdinalIgnoreCase))
            .Select(e =>
            {
                var loc = GetLocation(e);
                return new Helipad(GetActorLabel(e), loc.X, loc.Y, loc.Z);
            })
            .ToList();

        var destructionCaches = exports
            .Where(e => ClassName(e).Contains("DestructionCache", StringComparison.OrdinalIgnoreCase))
            .Select(e =>
            {
                var loc = GetLocation(e);
                return new DestructionCacheRecord(
                    GetActorLabel(e),
                    ClassName(e),
                    loc.X, loc.Y, loc.Z);
            })
            .ToList();

        var teamSpawnGroups = exports
            .Where(e => ClassName(e).Equals("SQTeamSpawnGroup", StringComparison.OrdinalIgnoreCase))
            .Select(ExtractTeamSpawnEntry)
            .ToList();

        var teamSpawnPoints = exports
            .Where(e => ClassName(e).Equals("SQTeamSpawnPoint", StringComparison.OrdinalIgnoreCase))
            .Select(ExtractTeamSpawnEntry)
            .ToList();

        MapBoundaryRecord? mapBoundary = null;
        var mapBoundaryActor = exports
            .FirstOrDefault(e => ClassName(e).Equals("SQMapBoundary", StringComparison.OrdinalIgnoreCase));
        if (mapBoundaryActor != null)
        {
            var loc = GetLocation(mapBoundaryActor);
            mapBoundary = new MapBoundaryRecord(
                GetActorLabel(mapBoundaryActor),
                ClassName(mapBoundaryActor),
                loc.X, loc.Y, loc.Z,
                ExtractBoundaryPoints(mapBoundaryActor));
        }

        WorldSettingsRecord? worldSettings = null;
        var worldSettingsActor = exports
            .FirstOrDefault(e => ClassName(e).Equals("SQWorldSettings", StringComparison.OrdinalIgnoreCase));
        if (worldSettingsActor != null)
        {
            Point2D? Corner(string prop)
            {
                var actor = LoadRef(worldSettingsActor.GetOrDefault<FPackageIndex?>(prop));
                if (actor == null) return null;
                var l = GetLocation(actor);
                return new Point2D(l.X, l.Y);
            }
            var texRef = worldSettingsActor.GetOrDefault<FPackageIndex?>("MapTexture");
            var texName = texRef == null || texRef.IsNull ? null : texRef.ResolvedObject?.Name.Text;
            worldSettings = new WorldSettingsRecord(
                texName,
                Corner("MapTextureCornerZero"),
                Corner("MapTextureCornerOne"),
                Number(worldSettingsActor, "SeaLevel"),
                Number(worldSettingsActor, "HelicoptersAltitudeThreshold"));
        }

        LaneGraphRecord? laneGraph = null;
        var initializer = exports
            .FirstOrDefault(e => ClassName(e).Contains("RAASLaneInitializer", StringComparison.OrdinalIgnoreCase));
        if (initializer != null)
        {
            laneGraph = ExtractLaneGraph(initializer);
        }

        var counts = new CountsRecord(
            clusters.Count,
            orphanCaptureZones.Count,
            mains.Count,
            noDeployZones.Count,
            protectionZones.Count,
            vehicleSpawners.Count,
            deployables.Count,
            helipads.Count,
            destructionCaches.Count,
            teamSpawnGroups.Count,
            teamSpawnPoints.Count,
            mapBoundary != null,
            laneGraph != null);

        return new LayerData(
            layerName,
            levelPath,
            mains,
            clusters,
            orphanCaptureZones,
            noDeployZones,
            protectionZones,
            stagingZones,
            vehicleSpawners,
            deployables,
            helipads,
            destructionCaches,
            teamSpawnGroups,
            teamSpawnPoints,
            mapBoundary,
            worldSettings,
            laneGraph,
            counts);
    }

    /// <summary>A numeric property that may be serialized as float, double or int.</summary>
    private static double? Number(UObject obj, string prop)
    {
        if (obj.TryGetValue(out float f, prop)) return f;
        if (obj.TryGetValue(out double d, prop)) return d;
        if (obj.TryGetValue(out int i, prop)) return i;
        return null;
    }

    /// <summary>
    /// World-space points of an SQMapBoundary's XYBoundary spline. Points are
    /// stored local to the spline component, so apply its scale and yaw and
    /// add its world location. Read through JSON because the spline curve
    /// struct has no typed accessor here.
    /// </summary>
    private static List<Point2D> ExtractBoundaryPoints(UObject boundaryActor)
    {
        var result = new List<Point2D>();
        var spline = LoadRef(boundaryActor.GetOrDefault<FPackageIndex?>("XYBoundary"));
        if (spline == null) return result;
        var origin = AccumulateWorldLocation(spline);
        var scale = spline.GetOrDefault("RelativeScale3D", new FVector(1, 1, 1));
        var yaw = spline.GetOrDefault<FRotator>("RelativeRotation").Yaw * Math.PI / 180.0;
        var points = Newtonsoft.Json.Linq.JObject.FromObject(spline, JsonSerializer.CreateDefault())
            .SelectToken("Properties.SplineCurves.Position.Points") as Newtonsoft.Json.Linq.JArray;
        if (points == null) return result;
        foreach (var pt in points)
        {
            var x = (pt.SelectToken("OutVal.X")?.ToObject<double>() ?? 0) * scale.X;
            var y = (pt.SelectToken("OutVal.Y")?.ToObject<double>() ?? 0) * scale.Y;
            result.Add(new Point2D(
                origin.X + x * Math.Cos(yaw) - y * Math.Sin(yaw),
                origin.Y + x * Math.Sin(yaw) + y * Math.Cos(yaw)));
        }
        return result;
    }

    // -- helpers --

    private static string ClassName(UObject obj) => obj.Class?.Name.Text ?? "";

    public static FVector PublicGetLocation(UObject obj) => GetLocation(obj);

    /// <summary>
    /// Load a layer's exports, including World Partition / One File Per Actor
    /// external actors. WP layers (e.g. Yehorivka_*_WP, Squad 10.6+) keep
    /// almost nothing in the .umap itself; each actor lives in its own package
    /// under the mount's Content/__ExternalActors__/ mirror of the level path:
    ///   SquadGame/Content/Maps/Yehorivka/Gameplay_Layers/Yehorivka_RAAS_v1_WP.umap
    ///   SquadGame/Content/__ExternalActors__/Maps/Yehorivka/Gameplay_Layers/Yehorivka_RAAS_v1_WP/**.uasset
    /// Non-WP layers have no such folder and get just the .umap exports.
    /// </summary>
    public static (List<UObject> exports, int externalPackages) LoadLayerExports(
        DefaultFileProvider provider, string packagePath)
    {
        var exports = provider.LoadPackage(packagePath).GetExports().ToList();
        _levelObjects = null;

        // Provider keys start with the mount point: "SquadGame/Content/Maps/..."
        // from the project root, or a bare "Content/Maps/..." if the root was
        // the Content folder. Missing the bare form silently drops every
        // external actor, so accept both.
        int split;
        if (packagePath.StartsWith("Content/", StringComparison.OrdinalIgnoreCase))
            split = "Content/".Length;
        else
        {
            var contentIdx = packagePath.IndexOf("/Content/", StringComparison.OrdinalIgnoreCase);
            if (contentIdx < 0) return (exports, 0);
            split = contentIdx + "/Content/".Length;
        }
        var externalPrefix = packagePath[..split] + "__ExternalActors__/" + packagePath[split..] + "/";

        var externalPackages = provider.Files.Keys
            .Where(k => k.StartsWith(externalPrefix, StringComparison.OrdinalIgnoreCase)
                     && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var key in externalPackages)
        {
            exports.AddRange(provider.LoadPackage(key[..^".uasset".Length]).GetExports());
        }

        // External actors reference each other (AttachParent, components)
        // as imports of the *level* package, e.g.
        //   Yehorivka_RAAS_v1_WP.PersistentLevel.BP_RAASLaneGraph_2.RootComponent
        // but the target lives in another external package, so CUE4Parse's
        // import resolution returns null. Index every loaded object by its
        // path below PersistentLevel so LoadRef can resolve those by hand.
        if (externalPackages.Count > 0)
        {
            _levelObjects = new Dictionary<string, UObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var obj in exports)
                _levelObjects.TryAdd(LevelRelativePath(obj.Name, obj.Outer), obj);
        }
        return (exports, externalPackages.Count);
    }

    // Objects of the layer currently being extracted, keyed by their path
    // below PersistentLevel. Only set for layers with external actors.
    private static Dictionary<string, UObject>? _levelObjects;

    private static string LevelRelativePath(string name, ResolvedObject? outer)
    {
        // Stop at PersistentLevel, and never include the package itself (the
        // outermost object). Yehorivka-style external actors keep the level
        // in their outer chain; OskilRiver's (10.7) hang straight off their
        // own package, and an import of the same actor names the level. Both
        // must reduce to the same "Actor.Component" key.
        var parts = new List<string> { name };
        for (var o = outer; o != null && o.Outer != null && o.Name.Text != "PersistentLevel"; o = o.Outer)
            parts.Add(o.Name.Text);
        parts.Reverse();
        return string.Join(".", parts);
    }

    /// <summary>
    /// Load a referenced object, falling back to the current layer's external
    /// actors when the reference crosses World Partition actor packages.
    /// </summary>
    public static UObject? LoadRef(FPackageIndex? index)
    {
        if (index == null || index.IsNull) return null;
        UObject? obj = null;
        try { obj = index.Load(); } catch { /* unresolvable import; fall through */ }
        if (obj != null || _levelObjects == null) return obj;
        var resolved = index.ResolvedObject;
        if (resolved == null) return null;
        return _levelObjects.TryGetValue(LevelRelativePath(resolved.Name.Text, resolved.Outer), out var hit) ? hit : null;
    }
    public static string PublicGetActorLabel(UObject obj) => GetActorLabel(obj);

    /// <summary>
    /// Get the actor's editor label, falling back to its package name when
    /// the label is missing OR empty (some auto-generated actors have an
    /// empty ActorLabel string instead of null).
    /// </summary>
    private static string GetActorLabel(UObject obj)
    {
        var label = obj.GetOrDefault<string?>("ActorLabel");
        return string.IsNullOrWhiteSpace(label) ? obj.Name : label!;
    }

    /// <summary>
    /// Get the world-space location of an actor by walking the
    /// RootComponent.RelativeLocation chain through all AttachParent links.
    /// Required because Squad's capture zones are attached to their parent
    /// cluster's scene root via AttachParent, so RelativeLocation alone is
    /// only the offset from the cluster, not the world position.
    /// </summary>
    private static FVector GetLocation(UObject obj)
    {
        var rootRef = obj.GetOrDefault<FPackageIndex?>("RootComponent");
        if (rootRef == null || rootRef.IsNull) return default;
        var root = LoadRef(rootRef);
        if (root == null) return default;
        return AccumulateWorldLocation(root);
    }

    /// <summary>
    /// Walk a SceneComponent's AttachParent chain and compose its RelativeLocation
    /// + RelativeRotation up the hierarchy to compute the effective world
    /// location. Required because Squad's AAS layouts ship as a single template
    /// blueprint actor (BP_AASGraph_C) whose RootComponent has both a
    /// translation AND a yaw rotation; child capture-zone actors live in the
    /// blueprint's local frame, so a translation-only walk gave wildly wrong
    /// world positions whenever the level designer rotated the template
    /// (Manicouagan/GooseBay/PacificProvingGrounds AAS were all yawed -65 to
    /// -90 degrees, which placed the unrotated extracted positions hundreds
    /// of meters outside the playable area).
    ///
    /// We only handle yaw (Z-axis) rotation since Squad maps are flat. Pitch
    /// and roll on layout actors are always zero in practice.
    /// </summary>
    private static FVector AccumulateWorldLocation(UObject sceneComponent)
    {
        // Build the leaf->root chain first.
        var chain = new List<UObject>();
        var current = sceneComponent;
        for (int hop = 0; hop < 16 && current != null; hop++)
        {
            chain.Add(current);
            var parentRef = current.GetOrDefault<FPackageIndex?>("AttachParent");
            if (parentRef == null || parentRef.IsNull) break;
            current = LoadRef(parentRef);
        }

        // Walk root->leaf so each child's local offset is rotated by the
        // accumulated yaw of all ancestors before being added.
        double worldX = 0, worldY = 0, worldZ = 0;
        double accumYawDeg = 0;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var comp = chain[i];
            var localLoc = comp.GetOrDefault<FVector>("RelativeLocation");
            var localRot = comp.GetOrDefault<FRotator>("RelativeRotation");

            var rad = accumYawDeg * Math.PI / 180.0;
            var cosY = Math.Cos(rad);
            var sinY = Math.Sin(rad);
            var rotatedX = localLoc.X * cosY - localLoc.Y * sinY;
            var rotatedY = localLoc.X * sinY + localLoc.Y * cosY;

            worldX += rotatedX;
            worldY += rotatedY;
            worldZ += localLoc.Z;
            accumYawDeg += localRot.Yaw;
        }

        return new FVector((float)worldX, (float)worldY, (float)worldZ);
    }

    private static FRotator GetRotation(UObject obj)
    {
        var rootRef = obj.GetOrDefault<FPackageIndex?>("RootComponent");
        if (rootRef == null || rootRef.IsNull) return default;
        var root = LoadRef(rootRef);
        if (root == null) return default;
        return root.GetOrDefault<FRotator>("RelativeRotation");
    }

    /// <summary>
    /// Find the parent actor of a scene component by walking AttachParent
    /// up to a SceneComponent whose Outer is a different actor than the one
    /// we started with. Used to associate capture zones with their parent
    /// cluster via the actual UE actor hierarchy.
    /// </summary>
    private static UObject? GetAttachParentActor(UObject actor)
    {
        var rootRef = actor.GetOrDefault<FPackageIndex?>("RootComponent");
        if (rootRef == null || rootRef.IsNull) return null;
        var root = LoadRef(rootRef);
        if (root == null) return null;
        var parentRef = root.GetOrDefault<FPackageIndex?>("AttachParent");
        if (parentRef == null || parentRef.IsNull) return null;
        var parentComp = LoadRef(parentRef);
        if (parentComp == null) return null;
        // The parent component's Outer is the parent actor (ResolvedObject -> UObject)
        return parentComp.Outer?.Load();
    }

    /// <summary>
    /// Find a child component of an actor by class-name substring. Walks both
    /// InstanceComponents and BlueprintCreatedComponents arrays.
    /// </summary>
    private static UObject? FindComponent(UObject actor, string classNameFragment)
    {
        foreach (var arrayProp in new[] { "InstanceComponents", "BlueprintCreatedComponents" })
        {
            var refs = actor.GetOrDefault<FPackageIndex[]?>(arrayProp);
            if (refs == null) continue;
            foreach (var compRef in refs)
            {
                if (compRef.IsNull) continue;
                var comp = LoadRef(compRef);
                if (comp == null) continue;
                if (ClassName(comp).Contains(classNameFragment, StringComparison.OrdinalIgnoreCase))
                    return comp;
            }
        }
        return null;
    }

    /// <summary>
    /// Strip a UE enum-namespace prefix like "ESQTeam::Team_One" to just "Team_One".
    /// Matches the editor extractor's behavior of using enum.name.
    /// </summary>
    private static string? StripEnumNamespace(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        var idx = raw.IndexOf("::", StringComparison.Ordinal);
        if (idx < 0) return raw;
        return raw[(idx + 2)..];
    }

    /// <summary>
    /// Read FlagName as a string. The property is FText with SourceString
    /// holding the English name like "Logging Camp".
    /// </summary>
    private static string? ReadFlagName(UObject? component)
    {
        if (component == null) return null;
        var flagText = component.GetOrDefault<FText?>("FlagName");
        if (flagText == null) return null;
        return flagText.Text;
    }

    /// <summary>
    /// Extract the lane prefix from an actor label like "A1-Logging Camp" -> "A1".
    /// Used to associate capture zones with their parent cluster.
    /// </summary>
    private static string? ExtractLanePrefix(string label)
    {
        if (string.IsNullOrEmpty(label)) return null;
        var dashIdx = label.IndexOf('-');
        if (dashIdx <= 0) return null;
        var prefix = label[..dashIdx];
        // Heuristic: prefix should look like a lane code (letter + digits, max 3 chars)
        if (prefix.Length > 3) return null;
        if (!char.IsLetter(prefix[0])) return null;
        return prefix;
    }

    private static Main ExtractMain(UObject actor)
    {
        var loc = GetLocation(actor);
        return new Main(
            GetActorLabel(actor),
            actor.Name,
            ClassName(actor),
            loc.X, loc.Y, loc.Z);
    }

    private static Cluster ExtractCluster(UObject actor, List<CaptureZoneRecord> children)
    {
        var loc = GetLocation(actor);
        // Cluster radius lives on the Sphere instance component (CapsuleComponent
        // or SphereComponent). Look for it.
        double? sphereRadius = null;
        var sphere = FindComponent(actor, "Sphere");
        if (sphere != null)
        {
            sphereRadius = sphere.GetOrDefault<float>("SphereRadius");
            if (sphereRadius == 0.0) sphereRadius = null;
        }
        return new Cluster(
            GetActorLabel(actor),
            actor.Name,
            ClassName(actor),
            sphereRadius,
            loc.X, loc.Y, loc.Z,
            children);
    }

    private static CaptureZoneRecord ExtractCaptureZone(UObject actor)
    {
        var loc = GetLocation(actor);
        var sqComp = FindComponent(actor, "SQCaptureZone");
        var flagName = ReadFlagName(sqComp);
        double? sphereRadius = null;
        var sphere = FindComponent(actor, "Sphere");
        if (sphere != null)
        {
            sphereRadius = sphere.GetOrDefault<float>("SphereRadius");
            if (sphereRadius == 0.0) sphereRadius = null;
        }
        return new CaptureZoneRecord(
            GetActorLabel(actor),
            ClassName(actor),
            flagName,
            sphereRadius,
            loc.X, loc.Y, loc.Z);
    }

    private static NoDeployZone ExtractNoDeployZone(UObject actor)
    {
        var loc = GetLocation(actor);
        var zoneType = actor.GetOrDefault<string?>("ZoneType")
                       ?? actor.GetOrDefault<FName?>("ZoneType")?.Text;
        return new NoDeployZone(
            GetActorLabel(actor),
            zoneType,
            loc.X, loc.Y, loc.Z);
    }

    private static ProtectionZone ExtractProtectionZone(UObject actor)
    {
        var loc = GetLocation(actor);
        var teamid = actor.GetOrDefault<string?>("TeamId")
                     ?? actor.GetOrDefault<FName?>("TeamId")?.Text;
        var lockDist = actor.GetOrDefault<float>("DeployableLockDistance");
        return new ProtectionZone(
            GetActorLabel(actor),
            teamid,
            lockDist == 0.0 ? null : lockDist,
            loc.X, loc.Y, loc.Z);
    }

    private static string? ReadTeamProperty(UObject obj)
    {
        // Team is usually a ByteProperty / EnumProperty serialized as
        // "ESQTeam::Team_One". CUE4Parse may surface it as FName or string.
        var raw = obj.GetOrDefault<FName?>("Team")?.Text
                  ?? obj.GetOrDefault<string?>("Team");
        return StripEnumNamespace(raw);
    }

    private static VehicleSpawnerRecord ExtractVehicleSpawner(UObject actor)
    {
        var loc = GetLocation(actor);
        var rot = GetRotation(actor);
        var maxNum = actor.GetOrDefault<int?>("MaxNumber");
        return new VehicleSpawnerRecord(
            GetActorLabel(actor),
            ClassName(actor),
            ReadTeamProperty(actor),
            maxNum,
            loc.X, loc.Y, loc.Z,
            rot.Pitch, rot.Yaw, rot.Roll);
    }

    private static DeployableRecord ExtractDeployable(UObject actor)
    {
        var loc = GetLocation(actor);
        return new DeployableRecord(
            GetActorLabel(actor),
            ClassName(actor),
            ReadTeamProperty(actor),
            loc.X, loc.Y, loc.Z);
    }

    private static TeamSpawnEntry ExtractTeamSpawnEntry(UObject actor)
    {
        var loc = GetLocation(actor);
        return new TeamSpawnEntry(
            GetActorLabel(actor),
            ClassName(actor),
            ReadTeamProperty(actor),
            loc.X, loc.Y, loc.Z);
    }

    /// <summary>
    /// Extract the lane graph from the SQRAASLaneInitializer component.
    /// The graph lives in the "AAS Lanes" array property; each element is a
    /// SQDesignAASLane struct with LaneName + AASLaneLinks fields. The link
    /// field names carry blueprint variable hash suffixes (per UE convention)
    /// so we read the array as a generic JObject and look up the fields by
    /// prefix to be hash-agnostic.
    /// </summary>
    private static LaneGraphRecord? ExtractLaneGraph(UObject initializer)
    {
        // The simplest robust way: serialize the initializer's properties
        // to JObject and walk the array. CUE4Parse's JSON serialization
        // already resolves the hash-suffixed names.
        var jsonText = JsonConvert.SerializeObject(initializer);
        var root = Newtonsoft.Json.Linq.JObject.Parse(jsonText);
        var lanesArray = root["Properties"]?["AAS Lanes"] as Newtonsoft.Json.Linq.JArray;
        if (lanesArray == null) return null;

        var lanes = new List<LaneRecord>();
        foreach (var laneTok in lanesArray)
        {
            var laneObj = laneTok as Newtonsoft.Json.Linq.JObject;
            if (laneObj == null) continue;

            string? laneName = null;
            string? colorHex = null;
            Newtonsoft.Json.Linq.JArray? linksArr = null;

            foreach (var prop in laneObj.Properties())
            {
                var n = prop.Name;
                if (n.StartsWith("LaneName", StringComparison.OrdinalIgnoreCase))
                    laneName = prop.Value?.ToString();
                else if (n.StartsWith("LaneNodesColor", StringComparison.OrdinalIgnoreCase))
                    colorHex = prop.Value?["Hex"]?.ToString();
                else if (n.StartsWith("AASLaneLinks", StringComparison.OrdinalIgnoreCase))
                    linksArr = prop.Value as Newtonsoft.Json.Linq.JArray;
            }

            if (laneName == null) continue;

            var links = new List<LaneLink>();
            if (linksArr != null)
            {
                foreach (var linkTok in linksArr)
                {
                    var linkObj = linkTok as Newtonsoft.Json.Linq.JObject;
                    if (linkObj == null) continue;
                    var nodeA = ExtractNodeRefName(linkObj["NodeA"]);
                    var nodeB = ExtractNodeRefName(linkObj["NodeB"]);
                    links.Add(new LaneLink(nodeA, nodeB));
                }
            }

            lanes.Add(new LaneRecord(laneName, colorHex, links));
        }

        return new LaneGraphRecord(lanes);
    }

    /// <summary>
    /// Pull the actor name out of an FPackageIndex JObject — strip the
    /// "Class'Path:Sub.Name'" prefix wrapper and return just the bare name.
    /// </summary>
    private static string? ExtractNodeRefName(Newtonsoft.Json.Linq.JToken? refToken)
    {
        var objName = refToken?["ObjectName"]?.ToString();
        if (string.IsNullOrEmpty(objName)) return null;
        // Format: "BP_CaptureZoneCluster_C'Manicouagan_RAAS_v1:PersistentLevel.A1-CaptureZoneCluster'"
        var dotIdx = objName.LastIndexOf('.');
        var quoteIdx = objName.LastIndexOf('\'');
        if (dotIdx > 0 && quoteIdx > dotIdx)
            return objName[(dotIdx + 1)..quoteIdx];
        return objName;
    }
}

// ----------------------------------------------------------------------------
// Program — argument parsing + extraction loop.
// ----------------------------------------------------------------------------

public static class Program
{
    private const string DefaultTestLayer = "Manicouagan_RAAS_v1";

    public static int Main(string[] args)
    {
        // Parse args
        bool extractAll = false;
        bool dumpClasses = false;
        string? specificLayer = null;
        string? filter = null;
        string? squadContentRoot = null;
        string? outputDir = null;
        var dumpAssets = new List<string>();
        var findFiles = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--all") extractAll = true;
            else if (arg == "--dump-classes") dumpClasses = true;
            else if (arg == "--layer" && i + 1 < args.Length) specificLayer = args[++i];
            else if (arg == "--filter" && i + 1 < args.Length) filter = args[++i];
            else if (arg == "--out" && i + 1 < args.Length) outputDir = args[++i];
            else if (arg == "--content-root" && i + 1 < args.Length) squadContentRoot = args[++i];
            else if (arg == "--dump-asset")
            {
                // Fail loudly: falling through would run the default
                // smoke-test extraction and overwrite real spatial output.
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("ERROR: --dump-asset requires a value.");
                    return 1;
                }
                dumpAssets.Add(args[++i]);
            }
            else if (arg == "--find-files")
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("ERROR: --find-files requires a value.");
                    return 1;
                }
                findFiles.Add(args[++i]);
            }
            else if (arg == "--help" || arg == "-h") { PrintHelp(); return 0; }
        }

        // Resolve Squad SDK content root: CLI flag > env var > error
        // No hardcoded default — installs vary across machines.
        squadContentRoot ??= Environment.GetEnvironmentVariable("SQUAD_SDK_CONTENT");
        if (string.IsNullOrEmpty(squadContentRoot))
        {
            Console.Error.WriteLine("ERROR: Squad SDK content root not set.");
            Console.Error.WriteLine("  Pass --content-root <path>");
            Console.Error.WriteLine("  Or set the SQUAD_SDK_CONTENT environment variable.");
            Console.Error.WriteLine("  Example: export SQUAD_SDK_CONTENT=$HOME/SquadEditor/Squad");
            return 1;
        }

        Console.WriteLine("=== SquadSpatialExtractor ===");

        if (!Directory.Exists(squadContentRoot))
        {
            Console.Error.WriteLine($"ERROR: Squad content root does not exist: {squadContentRoot}");
            return 1;
        }

        // The root must be the project folder (the one holding
        // SquadGame.uproject), not its Content/ subfolder. From Content/,
        // CUE4Parse never sees Plugins/, so every expansion map (AlBasrah,
        // BlackCoast, Harju, Sanxian, OskilRiver) is silently left out.
        if (Directory.GetFiles(squadContentRoot, "*.uproject").Length == 0)
        {
            var parent = Path.GetFullPath(Path.Combine(squadContentRoot, ".."));
            if (Directory.GetFiles(parent, "*.uproject").Length == 0)
            {
                Console.Error.WriteLine($"ERROR: no .uproject in {squadContentRoot} or its parent.");
                Console.Error.WriteLine("  Point --content-root at the Squad project folder (holds SquadGame.uproject).");
                return 1;
            }
            Console.WriteLine($"NOTE: {squadContentRoot} has no .uproject; using the project folder {parent}");
            Console.WriteLine("      so that expansion maps under Plugins/ are included.");
            squadContentRoot = parent;
        }

        // Resolve output dir: CLI flag > env var > <content-root>/../Saved/SquadMapsExport/spatial
        outputDir ??= Environment.GetEnvironmentVariable("SQUAD_SDK_SPATIAL_OUT");
        if (string.IsNullOrEmpty(outputDir))
        {
            // Default sibling of the content root: <root>/../Saved/SquadMapsExport/spatial
            var savedDir = Path.GetFullPath(Path.Combine(squadContentRoot, "..", "Saved", "SquadMapsExport", "spatial"));
            outputDir = savedDir;
        }

        Console.WriteLine($"Project root:       {squadContentRoot}");
        Console.WriteLine($"Output directory:   {outputDir}");
        Directory.CreateDirectory(outputDir);

        var versions = new VersionContainer(EGame.GAME_Squad);
        var provider = new DefaultFileProvider(
            squadContentRoot,
            SearchOption.AllDirectories,
            versions: versions,
            pathComparer: StringComparer.OrdinalIgnoreCase);

        Console.WriteLine("Initializing file provider...");
        provider.Initialize();
        Console.WriteLine($"  {provider.Files.Count} files seen.");

        // --find-files: print the provider's keys containing a substring and
        // exit. Shows how CUE4Parse names files (mount prefix, case) when a
        // path built by hand, like the WP external actor prefix, stops matching.
        if (findFiles.Count > 0)
        {
            foreach (var needle in findFiles)
            {
                var matches = provider.Files.Keys
                    .Where(k => k.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(k => k)
                    .ToList();
                Console.WriteLine($"=== --find-files {needle} → {matches.Count} match(es)");
                foreach (var key in matches.Take(50)) Console.WriteLine($"  {key}");
                if (matches.Count > 50) Console.WriteLine($"  ... {matches.Count - 50} more");
            }
            return 0;
        }

        // --dump-asset: print every export of each matching .uasset as JSON
        // and exit. Used to read blueprint defaults (e.g. projectile
        // InitialSpeed / gravity scale) without opening the editor.
        if (dumpAssets.Count > 0)
        {
            foreach (var needle in dumpAssets)
            {
                var matches = provider.Files.Keys
                    .Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)
                             && k.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(k => k)
                    .ToList();
                Console.WriteLine($"=== --dump-asset {needle} → {matches.Count} match(es)");
                foreach (var key in matches)
                {
                    var packagePath = key.Substring(0, key.Length - ".uasset".Length);
                    Console.WriteLine($"--- {packagePath}");
                    try
                    {
                        var exports = provider.LoadPackage(packagePath).GetExports();
                        Console.WriteLine(JsonConvert.SerializeObject(exports, Formatting.Indented));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"  FAILED: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
            return 0;
        }

        // Find all gameplay layer umaps — these live under:
        //   Maps/<MapName>/Gameplay_Layers/<Layer>.umap     (standard PvP layers)
        //   Coop/Maps/*/<Layer>.umap                        (Fireteam / Coop layers)
        //   Coop/Maps/*/Layers/<Layer>.umap                 (some Coop variants)
        //   Plugins/Expansions/<Map>/Content/Maps/Layers/<Layer>.umap
        //                                                   (OskilRiver, Squad 10.7+)
        var gameplayLayers = provider.Files
            .Where(kvp => kvp.Key.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)
                       && (kvp.Key.Contains("Gameplay_Layers/", StringComparison.OrdinalIgnoreCase)
                           || kvp.Key.Contains("Coop/Maps/", StringComparison.OrdinalIgnoreCase)
                           || kvp.Key.Contains("/Content/Maps/Layers/", StringComparison.OrdinalIgnoreCase)))
            // Exclude base/art/lighting sub-levels (only want the actual gameplay layers)
            .Where(kvp => !kvp.Key.Contains("/Art_Layers/", StringComparison.OrdinalIgnoreCase)
                       && !kvp.Key.Contains("/Lighting/", StringComparison.OrdinalIgnoreCase)
                       && !kvp.Key.Contains("/Development/", StringComparison.OrdinalIgnoreCase)
                       && !kvp.Key.Contains("/Automation/", StringComparison.OrdinalIgnoreCase)
                       && !kvp.Key.Contains("_Level.", StringComparison.OrdinalIgnoreCase))
            .Select(kvp => kvp.Key)
            .OrderBy(p => p)
            .ToList();

        // Filter to selected layers
        List<string> targets;
        if (specificLayer != null)
        {
            targets = gameplayLayers
                .Where(p => Path.GetFileNameWithoutExtension(p).Equals(specificLayer, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Console.WriteLine($"Filter: --layer {specificLayer} → {targets.Count} match(es)");
        }
        else if (filter != null)
        {
            // Comma-separated substrings: a layer matches if it contains any.
            var needles = filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            targets = gameplayLayers
                .Where(p => needles.Any(n => Path.GetFileNameWithoutExtension(p).Contains(n, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            Console.WriteLine($"Filter: --filter '{filter}' → {targets.Count} match(es)");
        }
        else if (extractAll)
        {
            targets = gameplayLayers;
            Console.WriteLine($"--all → {targets.Count} layers");
        }
        else
        {
            targets = gameplayLayers
                .Where(p => Path.GetFileNameWithoutExtension(p).Equals(DefaultTestLayer, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Console.WriteLine($"Default test layer: {DefaultTestLayer} → {targets.Count} match(es)");
        }

        if (targets.Count == 0)
        {
            Console.Error.WriteLine("No matching layers. Use --help for options.");
            return 2;
        }

        var index = new List<object>();
        int successCount = 0;
        int failCount = 0;

        foreach (var levelPath in targets)
        {
            var packagePath = levelPath[..^".umap".Length];
            var layerName = Path.GetFileNameWithoutExtension(levelPath);
            Console.Write($"  [{layerName}]... ");
            try
            {
                var (layerExports, externalPackages) = LayerExtractor.LoadLayerExports(provider, packagePath);
                if (externalPackages > 0) Console.Write($"(+{externalPackages} external actors) ");

                if (dumpClasses)
                {
                    Console.WriteLine();
                    var allExports = layerExports;
                    var byClass = allExports
                        .GroupBy(e => e.Class?.Name.Text ?? "<no-class>")
                        .OrderByDescending(g => g.Count())
                        .ToList();
                    Console.WriteLine($"  {allExports.Count} exports, {byClass.Count} unique classes:");
                    foreach (var grp in byClass)
                    {
                        Console.WriteLine($"    {grp.Count(),5}  {grp.Key}");
                    }
                    Console.WriteLine();
                    Console.WriteLine($"  Capture/Zone-related exports:");
                    foreach (var e in allExports.Where(e => {
                        var n = e.Class?.Name.Text ?? "";
                        return n.Contains("Capture", StringComparison.OrdinalIgnoreCase)
                            || n.Contains("Zone", StringComparison.OrdinalIgnoreCase);
                    }))
                    {
                        var label = e.GetOrDefault<string?>("ActorLabel") ?? e.Name;
                        Console.WriteLine($"    [{e.Class?.Name.Text}] {label}  (export.Name={e.Name})");
                    }
                    Console.WriteLine();
                    Console.WriteLine($"  Map/Marker/Boundary exports (with locations):");
                    foreach (var e in allExports.Where(e => {
                        var n = e.Class?.Name.Text ?? "";
                        return n.Contains("Marker", StringComparison.OrdinalIgnoreCase)
                            || n.Contains("Boundary", StringComparison.OrdinalIgnoreCase)
                            || n.Contains("Bound", StringComparison.OrdinalIgnoreCase)
                            || n.Equals("SQWorldSettings", StringComparison.OrdinalIgnoreCase);
                    }))
                    {
                        var label = e.GetOrDefault<string?>("ActorLabel") ?? e.Name;
                        var loc = LayerExtractor.PublicGetLocation(e);
                        Console.WriteLine($"    [{e.Class?.Name.Text}] {label}  @ ({loc.X:F0}, {loc.Y:F0}, {loc.Z:F0})  (export.Name={e.Name})");
                    }
                    Console.WriteLine();
                    Console.WriteLine($"  World settings / map boundary (full JSON, for minimap corners and border):");
                    foreach (var e in allExports.Where(e => {
                        var n = e.Class?.Name.Text ?? "";
                        return n.Equals("SQWorldSettings", StringComparison.OrdinalIgnoreCase)
                            || n.Equals("SQMapBoundary", StringComparison.OrdinalIgnoreCase)
                            || (n.Contains("Spline", StringComparison.OrdinalIgnoreCase)
                                && (e.Outer?.Name.Text ?? "").Contains("Boundary", StringComparison.OrdinalIgnoreCase));
                    }))
                    {
                        var json = JsonConvert.SerializeObject(e, Formatting.Indented);
                        Console.WriteLine($"    --- [{e.Class?.Name.Text}] {e.Name} (outer={e.Outer?.Name.Text})");
                        Console.WriteLine(json.Length > 12000 ? json[..12000] + "\n  ... (truncated)" : json);
                    }
                    Console.WriteLine();
                    Console.WriteLine($"  LevelStreaming entries (with transform):");
                    foreach (var e in allExports.Where(e => (e.Class?.Name.Text ?? "").Contains("LevelStreaming", StringComparison.OrdinalIgnoreCase)))
                    {
                        var pkg = e.GetOrDefault<FSoftObjectPath?>("WorldAsset");
                        var pkgName = pkg?.AssetPathName.Text ?? "<no-pkg>";
                        var lt = e.GetOrDefault<FTransform>("LevelTransform");
                        Console.WriteLine($"    [{e.Class?.Name.Text}] {e.Name} -> {pkgName}");
                        Console.WriteLine($"      LevelTransform.Translation: ({lt.Translation.X:F0}, {lt.Translation.Y:F0}, {lt.Translation.Z:F0})");
                        Console.WriteLine($"      LevelTransform.Rotation:    ({lt.Rotation.X:F3}, {lt.Rotation.Y:F3}, {lt.Rotation.Z:F3}, {lt.Rotation.W:F3})");
                    }

                    // Dump Coop-specific actors for Fireteam analysis
                    var coopObjective = allExports.FirstOrDefault(e =>
                        (e.Class?.Name.Text ?? "").Contains("DestructableObjective", StringComparison.OrdinalIgnoreCase));
                    if (coopObjective != null)
                    {
                        Console.WriteLine($"  === Sample BP_Coop_DestructableObjective_C: {coopObjective.Name} ===");
                        var coopJson = JsonConvert.SerializeObject(coopObjective, Formatting.Indented);
                        Console.WriteLine(coopJson.Length > 3000 ? coopJson[..3000] + "\n  ... (truncated)" : coopJson);
                        Console.WriteLine();
                    }
                    var selector = allExports.FirstOrDefault(e =>
                        (e.Class?.Name.Text ?? "").Contains("ChooseOneSelector", StringComparison.OrdinalIgnoreCase));
                    if (selector != null)
                    {
                        Console.WriteLine($"  === Sample ChooseOneSelector_C: {selector.Name} ===");
                        var selJson = JsonConvert.SerializeObject(selector, Formatting.Indented);
                        Console.WriteLine(selJson.Length > 3000 ? selJson[..3000] + "\n  ... (truncated)" : selJson);
                        Console.WriteLine();
                    }

                    Console.WriteLine();
                    Console.WriteLine($"  Detailed BP_CaptureZoneMain_C trace (RootComponent walk):");
                    foreach (var actor in allExports.Where(e => (e.Class?.Name.Text ?? "").Equals("BP_CaptureZoneMain_C", StringComparison.OrdinalIgnoreCase)))
                    {
                        Console.WriteLine($"    --- actor: {LayerExtractor.PublicGetActorLabel(actor)} (export.Name={actor.Name}) ---");
                        var rootRef = actor.GetOrDefault<FPackageIndex?>("RootComponent");
                        if (rootRef == null || rootRef.IsNull) { Console.WriteLine($"      <no RootComponent>"); continue; }
                        var current = LayerExtractor.LoadRef(rootRef);
                        for (int hop = 0; hop < 16 && current != null; hop++)
                        {
                            var local = current.GetOrDefault<FVector>("RelativeLocation");
                            var rot = current.GetOrDefault<FRotator>("RelativeRotation");
                            var scale = current.GetOrDefault<FVector>("RelativeScale3D");
                            var name = current.Name;
                            var clsName = current.Class?.Name.Text ?? "";
                            var outerName = current.Outer?.Name ?? "<no-outer>";
                            Console.WriteLine($"      hop {hop}: [{clsName}] {name} (outer={outerName})");
                            Console.WriteLine($"        Loc=({local.X:F0}, {local.Y:F0}, {local.Z:F0})  Rot=(p{rot.Pitch:F1}, y{rot.Yaw:F1}, r{rot.Roll:F1})  Scale=({scale.X:F2}, {scale.Y:F2}, {scale.Z:F2})");
                            var parentRef = current.GetOrDefault<FPackageIndex?>("AttachParent");
                            if (parentRef == null || parentRef.IsNull) break;
                            current = LayerExtractor.LoadRef(parentRef);
                        }
                    }

                    Console.WriteLine();
                    Console.WriteLine($"  Detailed BP_CaptureZone_C trace (first 2):");
                    foreach (var actor in allExports.Where(e => (e.Class?.Name.Text ?? "").Equals("BP_CaptureZone_C", StringComparison.OrdinalIgnoreCase)).Take(2))
                    {
                        Console.WriteLine($"    --- actor: {LayerExtractor.PublicGetActorLabel(actor)} (export.Name={actor.Name}) ---");
                        var rootRef = actor.GetOrDefault<FPackageIndex?>("RootComponent");
                        if (rootRef == null || rootRef.IsNull) { Console.WriteLine($"      <no RootComponent>"); continue; }
                        var current = LayerExtractor.LoadRef(rootRef);
                        for (int hop = 0; hop < 16 && current != null; hop++)
                        {
                            var local = current.GetOrDefault<FVector>("RelativeLocation");
                            var rot = current.GetOrDefault<FRotator>("RelativeRotation");
                            var name = current.Name;
                            var clsName = current.Class?.Name.Text ?? "";
                            var outerName = current.Outer?.Name ?? "<no-outer>";
                            Console.WriteLine($"      hop {hop}: [{clsName}] {name} (outer={outerName}) Loc=({local.X:F0}, {local.Y:F0}, {local.Z:F0}) Rot=(p{rot.Pitch:F1}, y{rot.Yaw:F1}, r{rot.Roll:F1})");
                            var parentRef = current.GetOrDefault<FPackageIndex?>("AttachParent");
                            if (parentRef == null || parentRef.IsNull) break;
                            current = LayerExtractor.LoadRef(parentRef);
                        }
                    }

                    successCount++;
                    continue;
                }

                var data = LayerExtractor.Extract(layerExports, layerName, packagePath);
                var jsonText = JsonConvert.SerializeObject(data, Formatting.Indented);
                var outPath = Path.Combine(outputDir, layerName + ".json");
                File.WriteAllText(outPath, jsonText);
                index.Add(new
                {
                    layerName = data.layerName,
                    levelPath = data.levelPath,
                    counts = data.counts,
                });
                Console.WriteLine($"OK ({data.counts.clusters} clusters, {data.counts.orphanCaptureZones} orphan CZs, lanes={data.laneGraph?.lanes?.Count ?? 0})");
                successCount++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL: {ex.Message}");
                failCount++;
            }
        }

        // Write index.json
        var indexPath = Path.Combine(outputDir, "index.json");
        File.WriteAllText(indexPath, JsonConvert.SerializeObject(index, Formatting.Indented));
        Console.WriteLine();
        Console.WriteLine($"=== Done: {successCount} succeeded, {failCount} failed ===");
        Console.WriteLine($"Output: {outputDir}");
        return failCount > 0 ? 4 : 0;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Usage: dotnet run -- [options]");
        Console.WriteLine();
        Console.WriteLine("Squad SDK content root (required, set one of these):");
        Console.WriteLine("  --content-root <path>     Path to your Squad SDK Squad/ folder");
        Console.WriteLine("                            (the directory containing SquadGame.uproject)");
        Console.WriteLine("  $SQUAD_SDK_CONTENT        Environment variable fallback");
        Console.WriteLine();
        Console.WriteLine("Selection:");
        Console.WriteLine("  --all                     Extract every gameplay layer in the SDK");
        Console.WriteLine("  --layer <Name>            Extract one layer by exact name (no .umap)");
        Console.WriteLine("  --filter <substring>      Extract all layers matching the substring");
        Console.WriteLine();
        Console.WriteLine("Output:");
        Console.WriteLine("  --out <dir>               Override output directory");
        Console.WriteLine("                            (default: <content-root>/../Saved/SquadMapsExport/spatial)");
        Console.WriteLine();
        Console.WriteLine("Diagnostics:");
        Console.WriteLine("  --dump-classes            Print actor classes + AttachParent chains for the selected layers");
        Console.WriteLine("  --find-files <substring>  List provider file keys containing the substring (first 50), then exit");
        Console.WriteLine("  --dump-asset <substring>  Print every export of matching .uasset files as JSON, then exit");
        Console.WriteLine("                            (repeatable; e.g. --dump-asset BP_Mortarround4)");
        Console.WriteLine();
        Console.WriteLine("  --help                    Show this help");
        Console.WriteLine();
        Console.WriteLine("With no selection arg, extracts " + DefaultTestLayer + " as a smoke test.");
    }
}
