"""
Headless minimap export from the Squad SDK editor.

Squad ships minimap textures as uncooked editor assets whose source art
is stored in an Unreal-only compressed form (TSF_BGRA8 / TSCF_UEDELTA),
so they can't be read from WSL the way the umaps are. The editor can
export them, and it runs headless.

Finds every Texture2D whose name contains "minimap" under a Maps/ folder
(base game and expansion plugins), exports each to PNG, and writes a
manifest with the asset path and pixel size.

Output: <ProjectDir>/Saved/SquadMapsExport/minimaps/<AssetName>.png
        <ProjectDir>/Saved/SquadMapsExport/minimaps/manifest.json

Copy this file to <SDK>/Squad/Content/Python/LevelScript/ and run it with
scripts/extraction/run_minimap_export.bat (see that file for the WSL
command).
"""
import json
import os

import unreal

OUT_DIR = unreal.Paths.convert_relative_path_to_full(
    unreal.Paths.project_saved_dir()) + "SquadMapsExport/minimaps"
os.makedirs(OUT_DIR, exist_ok=True)

registry = unreal.AssetRegistryHelpers.get_asset_registry()
registry.search_all_assets(True)

texture_class = unreal.TopLevelAssetPath("/Script/Engine", "Texture2D")
candidates = []
for data in registry.get_assets_by_class(texture_class, False):
    name = str(data.asset_name)
    path = str(data.package_name)
    if "minimap" in name.lower() and "/Maps/" in path:
        candidates.append((name, path))
candidates.sort()
unreal.log("MinimapExport: %d minimap textures found" % len(candidates))

manifest = []
for name, path in candidates:
    entry = {"name": name, "package": path, "exported": False}
    try:
        texture = unreal.EditorAssetLibrary.load_asset(path)
        if texture is None:
            entry["error"] = "load_asset returned None"
        else:
            filename = OUT_DIR + "/" + name + ".png"
            task = unreal.AssetExportTask()
            task.set_editor_property("object", texture)
            task.set_editor_property("filename", filename)
            task.set_editor_property("exporter", unreal.TextureExporterPNG())
            task.set_editor_property("automated", True)
            task.set_editor_property("prompt", False)
            task.set_editor_property("replace_identical", True)
            ok = unreal.Exporter.run_asset_export_task(task)
            entry["exported"] = bool(ok) and os.path.exists(filename)
            entry["width"] = texture.blueprint_get_size_x()
            entry["height"] = texture.blueprint_get_size_y()
    except Exception as exc:  # keep going; one bad texture shouldn't stop the rest
        entry["error"] = str(exc)
    unreal.log("MinimapExport: %s %s" % ("OK  " if entry["exported"] else "FAIL", path))
    manifest.append(entry)

with open(OUT_DIR + "/manifest.json", "w") as f:
    json.dump(manifest, f, indent=1)

done = sum(1 for e in manifest if e["exported"])
print("Minimap export complete: %d of %d exported to %s" % (done, len(manifest), OUT_DIR))
