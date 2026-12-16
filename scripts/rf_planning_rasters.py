"""Convert classified Vertical Mapper grids and render private clutter tiles."""

import json
import math
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

import numpy as np
import rasterio
from PIL import Image
from rasterio.features import geometry_mask
from rasterio.features import bounds as geometry_bounds
from rasterio.shutil import copy
from rasterio.transform import from_bounds
from rasterio.warp import Resampling, reproject, transform_bounds, transform_geom


def import_raster(source, target):
    with rasterio.open(source, driver="NWT_GRC") as raster:
        if not raster.crs or raster.width * raster.height > 250_000_000:
            raise ValueError("Clutter grid has missing georeferencing or exceeds the pixel limit.")
        if raster.count != 1 or raster.dtypes[0] not in ("uint8", "uint16"):
            raise ValueError("Expected a single classified raster band.")

        palette = raster.colormap(1)
        bounds = transform_bounds(raster.crs, "EPSG:4326", *raster.bounds, densify_pts=41)
        west, south, east, north = bounds
        if not (-180 <= west < east <= 180 and -90 <= south < north <= 90):
            raise ValueError("Clutter grid has invalid or unsupported geographic bounds.")
        if raster.crs.is_projected:
            resolution_m = max(raster.res) * raster.crs.linear_units_factor[1]
        else:
            resolution_m = max((north - south) / raster.height,
                               (east - west) / raster.width * math.cos(math.radians((north + south) / 2))) * 111_320
        copy(raster, target, driver="COG", compress="DEFLATE", overview_resampling="nearest")
        categories = []
        sidecar = Path(target + ".aux.xml")
        if sidecar.is_file():
            categories = [item.text for item in ET.parse(sidecar).findall("./PAMRasterBand/CategoryNames/Category")]
            sidecar.unlink()
        print(json.dumps({
            "bounds": bounds,
            "crs": raster.crs.to_string(),
            "resolutionM": resolution_m,
            "noData": raster.nodata,
            "palette": palette,
            "categories": categories,
        }, allow_nan=False))


def class_name(categories, code):
    label = categories[code] if code < len(categories) else None
    return label or f"Class {code}"


def render_tile(manifest_file, output):
    with open(manifest_file, encoding="utf-8") as stream:
        manifest = json.load(stream)
    bounds = manifest["bounds"]
    width = height = 256
    if manifest.get("preview"):
        span_x = bounds[2] - bounds[0]
        span_y = bounds[3] - bounds[1]
        scale = 1024 / max(span_x, span_y)
        width, height = max(1, round(span_x * scale)), max(1, round(span_y * scale))
    shape = (height, width)
    transform = from_bounds(*bounds, width, height)
    crs = "EPSG:3857"
    canvas = np.zeros((*shape, 4), dtype="uint8")
    remaining = np.ones(shape, dtype=bool)
    selected = set(manifest.get("classes") or [])
    unset = np.iinfo(np.uint32).max
    for layer in manifest["layers"]:
        if not remaining.any():
            break
        with rasterio.open(layer["path"], driver="GTiff") as raster:
            values = np.full(shape, unset, dtype="uint32")
            reproject(rasterio.band(raster, 1), values, dst_transform=transform, dst_crs=crs,
                      dst_nodata=unset, resampling=Resampling.nearest)
        categories = layer.get("categories", [])
        for code, color in layer["palette"].items():
            if not color[3]:
                continue
            code = int(code)
            visible = (values == code) & remaining
            if not selected or class_name(categories, code) in selected:
                canvas[visible] = color
            # A hidden class keeps its original layer precedence.
            remaining[visible] = False

    areas = [transform_geom("EPSG:4326", crs, area) for area in manifest["areas"]]
    if areas:
        canvas[geometry_mask(areas, shape, transform)] = 0
    Image.fromarray(canvas).save(output)


def project_statistics(manifest_file):
    with open(manifest_file, encoding="utf-8") as stream:
        manifest = json.load(stream)
    crs = "EPSG:6933"
    areas = [transform_geom("EPSG:4326", crs, area) for area in manifest["areas"]]
    extents = [geometry_bounds(area) for area in areas]
    west = min(b[0] for b in extents)
    south = min(b[1] for b in extents)
    east = max(b[2] for b in extents)
    north = max(b[3] for b in extents)
    span_x, span_y = east - west, north - south
    layers = manifest["layers"]
    resolution = max(min((layer["resolutionM"] for layer in layers), default=5),
                     math.sqrt(span_x * span_y / 2_000_000), max(span_x, span_y) / 4096)
    width, height = max(1, math.ceil(span_x / resolution)), max(1, math.ceil(span_y / resolution))
    shape = (height, width)
    transform = from_bounds(west, south, east, north, width, height)
    pixel_area = abs(transform.a * transform.e)
    remaining = geometry_mask(areas, shape, transform, invert=True)
    project_count = int(np.count_nonzero(remaining))
    classified_count = 0
    classes = {}
    unset = np.iinfo(np.uint32).max

    for layer in layers:
        if not remaining.any():
            break
        palette = {int(code): color for code, color in layer["palette"].items() if color[3]}
        if not palette:
            continue
        values = np.full(shape, unset, dtype="uint32")
        with rasterio.open(layer["path"], driver="GTiff") as raster:
            reproject(rasterio.band(raster, 1), values, dst_transform=transform, dst_crs=crs,
                      dst_nodata=unset, resampling=Resampling.nearest)
        valid = remaining & np.isin(values, list(palette))
        codes, counts = np.unique(values[valid], return_counts=True)
        categories = layer["categories"]
        for code, count in zip(codes, counts):
            code, count = int(code), int(count)
            name = class_name(categories, code)
            entry = classes.setdefault(name, {"name": name, "color": palette[code], "areaM2": 0})
            entry["areaM2"] += count * pixel_area
            classified_count += count
        remaining[valid] = False

    print(json.dumps({
        "projectAreaM2": project_count * pixel_area,
        "classifiedAreaM2": classified_count * pixel_area,
        "analysisResolutionM": max(abs(transform.a), abs(transform.e)),
        "classes": sorted(classes.values(), key=lambda entry: (-entry["areaM2"], entry["name"])),
    }, allow_nan=False))


if __name__ == "__main__":
    {"import": import_raster, "tile": render_tile, "statistics": project_statistics}[sys.argv[1]](*sys.argv[2:])
