#!/usr/bin/env python3
"""
Build a map's tile pyramid, single image and thumbnail from an SDK minimap PNG.

Input PNGs come from the headless editor export
(scripts/extraction/export_minimaps_from_sdk.py), which writes
<SDK>/Squad/Saved/SquadMapsExport/minimaps/<TextureName>.png.

For each texture this writes, under the assets directory:

  maps/tiles/<Name>/<z>/<x>/<y>.webp   z = 1..5, 256px tiles, x = column,
                                       y = row from the top; z has 2^z
                                       tiles a side
  maps/single/<Name>.webp              the 4096px image
  thumbnails/<Name>.webp               600px preview for the layer picker

Squad's source art is 4096px (2048px for some Seed maps), which is z=4.
z=5 here is a plain Lanczos upscale so the pyramid is complete;
scripts/upscale_tiles_to_z5.py can replace it with a Real-ESRGAN one
(delete the texture's 5/ folder first, it skips complete ones).

Usage:
  python3 scripts/build_tiles_from_sdk.py --minimaps-dir <dir> --assets assets \\
      T_Minimap_OskilRiver_Large T_Minimap_T_Yehorivka_Minimap_Large

A texture can be written under a different name with SRC=DEST.
An existing pyramid for a name is replaced.
"""
import argparse
import shutil
import sys
from pathlib import Path

from PIL import Image

Image.MAX_IMAGE_PIXELS = None
TILE = 256
BASE = 4096       # z=4
WEBP_QUALITY = 90


def build(src_png: Path, name: str, assets: Path) -> None:
    src = Image.open(src_png).convert('RGB')
    if src.size[0] != src.size[1]:
        raise SystemExit(f"{src_png}: not square ({src.size})")
    base = src if src.size[0] == BASE else src.resize((BASE, BASE), Image.LANCZOS)

    tiles_dir = assets / 'maps' / 'tiles' / name
    if tiles_dir.exists():
        shutil.rmtree(tiles_dir)
    count = 0
    for z in range(1, 6):
        n = 1 << z
        size = TILE * n
        level = base if size == BASE else base.resize((size, size), Image.LANCZOS)
        for x in range(n):
            col_dir = tiles_dir / str(z) / str(x)
            col_dir.mkdir(parents=True, exist_ok=True)
            for y in range(n):
                tile = level.crop((x * TILE, y * TILE, (x + 1) * TILE, (y + 1) * TILE))
                tile.save(col_dir / f'{y}.webp', 'WEBP', quality=WEBP_QUALITY)
                count += 1

    single = assets / 'maps' / 'single'
    single.mkdir(parents=True, exist_ok=True)
    base.save(single / f'{name}.webp', 'WEBP', quality=WEBP_QUALITY)

    thumbs = assets / 'thumbnails'
    thumbs.mkdir(parents=True, exist_ok=True)
    base.resize((600, 600), Image.LANCZOS).save(thumbs / f'{name}.webp', 'WEBP', quality=WEBP_QUALITY)
    print(f"  {name}: {count} tiles from {src_png.name} ({src.size[0]}px)")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--minimaps-dir', required=True, type=Path)
    ap.add_argument('--assets', required=True, type=Path)
    ap.add_argument('textures', nargs='+', help='TextureName or SRC=DEST')
    args = ap.parse_args()
    for spec in args.textures:
        src_name, _, dest = spec.partition('=')
        png = args.minimaps_dir / f'{src_name}.png'
        if not png.is_file():
            print(f"ERROR: {png} not found", file=sys.stderr)
            return 1
        build(png, dest or src_name, args.assets)
    return 0


if __name__ == '__main__':
    sys.exit(main())
