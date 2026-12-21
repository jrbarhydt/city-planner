"""Render the actual 3D Planner Hammer glTF model as a transparent inventory icon in Blender.

Run headlessly:
    blender --background --python tools/render_hammer_icon.py

Reads:
    assets/src/planner_hammer.gltf
    textures/hammer_{gold,iron,walnut,gem}*.png

Writes:
    nexus/icon/planner-hammer-blender-512.png   512x512 RGBA transparent Cycles render
    nexus/icon/planner_hammer_icon.blend        editable scene if you want to tweak angle/lighting
"""
import math
from pathlib import Path

import bpy
from mathutils import Euler, Vector

MOD_DIR = Path(__file__).resolve().parent.parent
GLTF_PATH = MOD_DIR / "assets" / "src" / "planner_hammer.gltf"
TEX_DIR = MOD_DIR / "textures"
OUT_DIR = MOD_DIR / "nexus" / "icon"
OUT_DIR.mkdir(parents=True, exist_ok=True)
OUT_PNG = OUT_DIR / "planner-hammer-blender-512.png"
OUT_BLEND = OUT_DIR / "planner_hammer_icon.blend"


def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def load_img(path, colorspace="sRGB"):
    img = bpy.data.images.load(str(path), check_existing=True)
    img.colorspace_settings.name = colorspace
    return img


def setup_pbr_material(mat, albedo_name, normal_name, mr_name, emissive_name=None, emissive_strength=0.0, normal_strength=1.15):
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()

    out = nt.nodes.new("ShaderNodeOutputMaterial")
    out.location = (450, 0)

    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.location = (120, 0)
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    # Albedo (sRGB)
    tex_a = nt.nodes.new("ShaderNodeTexImage")
    tex_a.location = (-360, 260)
    tex_a.image = load_img(TEX_DIR / albedo_name, "sRGB")
    nt.links.new(tex_a.outputs["Color"], bsdf.inputs["Base Color"])

    # MetallicRoughness (glTF layout: G = Roughness, B = Metallic)
    tex_mr = nt.nodes.new("ShaderNodeTexImage")
    tex_mr.location = (-460, -20)
    tex_mr.image = load_img(TEX_DIR / mr_name, "Non-Color")

    sep = nt.nodes.new("ShaderNodeSeparateColor")
    sep.location = (-160, -20)
    nt.links.new(tex_mr.outputs["Color"], sep.inputs["Color"])
    nt.links.new(sep.outputs["Green"], bsdf.inputs["Roughness"])
    nt.links.new(sep.outputs["Blue"], bsdf.inputs["Metallic"])

    # Normal map (OpenGL green-up)
    if normal_name:
        tex_n = nt.nodes.new("ShaderNodeTexImage")
        tex_n.location = (-460, -320)
        tex_n.image = load_img(TEX_DIR / normal_name, "Non-Color")

        nmap = nt.nodes.new("ShaderNodeNormalMap")
        nmap.location = (-160, -320)
        nmap.inputs["Strength"].default_value = normal_strength
        nt.links.new(tex_n.outputs["Color"], nmap.inputs["Color"])
        nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])

    # Emissive map (for glowing turquoise crown gem, socket ring & pommel gem)
    if emissive_name:
        tex_e = nt.nodes.new("ShaderNodeTexImage")
        tex_e.location = (-460, -600)
        tex_e.image = load_img(TEX_DIR / emissive_name, "sRGB")
        # Multiply by deep saturated teal so AgX preserves rich luminous turquoise instead of clipping to pale ice
        tint = nt.nodes.new("ShaderNodeMix")
        tint.data_type = "RGBA"
        tint.blend_type = "MULTIPLY"
        tint.inputs["Factor"].default_value = 1.0
        tint.inputs[7].default_value = (0.01, 0.72, 0.78, 1.0)
        tint.location = (-180, -600)
        nt.links.new(tex_e.outputs["Color"], tint.inputs[6])
        if "Emission Color" in bsdf.inputs:
            nt.links.new(tint.outputs[2], bsdf.inputs["Emission Color"])
            bsdf.inputs["Emission Strength"].default_value = emissive_strength
        elif "Emission" in bsdf.inputs:
            nt.links.new(tint.outputs[2], bsdf.inputs["Emission"])
            bsdf.inputs["Emission Strength"].default_value = emissive_strength
        if "Coat Weight" in bsdf.inputs:
            bsdf.inputs["Coat Weight"].default_value = 0.95
            bsdf.inputs["Coat Roughness"].default_value = 0.05


def setup_studio_world(scene):
    """Procedural warm-top / cool-rim studio environment so metallic gold has rich reflections."""
    world = bpy.data.worlds.new("IconStudioWorld")
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    nt.nodes.clear()

    out = nt.nodes.new("ShaderNodeOutputWorld")
    out.location = (600, 0)
    bg = nt.nodes.new("ShaderNodeBackground")
    bg.location = (360, 0)
    bg.inputs["Strength"].default_value = 1.15
    nt.links.new(bg.outputs["Background"], out.inputs["Surface"])

    # Directional gradient for crisp metallic specular bands
    tc = nt.nodes.new("ShaderNodeTexCoord")
    tc.location = (-520, 0)
    sep = nt.nodes.new("ShaderNodeSeparateXYZ")
    sep.location = (-320, 0)
    nt.links.new(tc.outputs["Generated"], sep.inputs["Vector"])

    # Soft studio ramp: warm golden upper hemisphere, dark slate horizon, subtle cool bounce below
    ramp = nt.nodes.new("ShaderNodeValToRGB")
    ramp.location = (-80, 0)
    elts = ramp.color_ramp.elements
    elts[0].position = 0.0
    elts[0].color = (0.04, 0.06, 0.11, 1.0)
    elts[1].position = 1.0
    elts[1].color = (1.0, 0.88, 0.68, 1.0)
    e_mid = ramp.color_ramp.elements.new(0.42)
    e_mid.color = (0.14, 0.15, 0.20, 1.0)
    e_band = ramp.color_ramp.elements.new(0.68)
    e_band.color = (0.95, 0.78, 0.48, 1.0)
    nt.links.new(sep.outputs["Z"], ramp.inputs["Fac"])
    nt.links.new(ramp.outputs["Color"], bg.inputs["Color"])


def add_area_light(name, location, target, energy, color, size):
    data = bpy.data.lights.new(name=name, type="AREA")
    data.energy = energy
    data.color = color
    data.size = size
    obj = bpy.data.objects.new(name=name, object_data=data)
    bpy.context.scene.collection.objects.link(obj)
    obj.location = Vector(location)
    direction = Vector(target) - obj.location
    obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    return obj


def main():
    clear_scene()
    scene = bpy.context.scene

    # Import our actual glTF hammer (Blender imports glTF +Y up as Blender +Z up!)
    bpy.ops.import_scene.gltf(filepath=str(GLTF_PATH))

    # Hook up our exact 4 PBR materials
    mat_specs = {
        "gold_head": ("hammer_gold.png", "hammer_gold_n.png", "hammer_gold_mr.png", None, 0.0, 1.35),
        "iron_face": ("hammer_iron.png", "hammer_iron_n.png", "hammer_iron_mr.png", None, 0.0, 1.35),
        "walnut_shaft": ("hammer_walnut.png", "hammer_walnut_n.png", "hammer_walnut_mr.png", None, 0.0, 1.25),
        "teal_gem": ("hammer_gem.png", "hammer_gem_n.png", "hammer_gem_mr.png", "hammer_gem_e.png", 1.35, 0.7),
    }
    for name, spec in mat_specs.items():
        mat = bpy.data.materials.get(name)
        if mat is not None:
            setup_pbr_material(mat, *spec)

    # Create a root empty so we can pose the hammer cleanly in classic diagonal 3/4 inventory orientation
    root = bpy.data.objects.new("HammerPivot", None)
    scene.collection.objects.link(root)
    mesh_objs = [o for o in scene.objects if o.type == "MESH"]
    for o in mesh_objs:
        o.parent = root

    # Center the hammer vertically around origin (original Blender Z spans -0.237..+0.430, mid ~ +0.096)
    for o in mesh_objs:
        o.location = Vector((0.0, 0.0, -0.096))

    # Pose for camera looking from -Y toward +Y:
    # - Tilt diagonally bottom-left to top-right (-43 deg around Y in camera plane)
    # - Turn slightly around local Z so we see BOTH the ornate diamond cheek AND one octagonal iron striking face
    # - Pitch slightly forward/upward (-14 deg around X) so BOTH the glowing top crown gem AND glowing underside socket ring are clearly visible!
    root.rotation_mode = "XYZ"
    # Apply local spin first via a child empty so diagonal tilt stays crisp in screen space
    spin = bpy.data.objects.new("HammerSpin", None)
    scene.collection.objects.link(spin)
    spin.parent = root
    for o in mesh_objs:
        o.parent = spin
    # Local spin: classic 3/4 wide hammer silhouette (Z=-90 is pure side cheek, Z=0 is straight-on iron face)
    spin.rotation_euler = Euler((math.radians(-6), math.radians(0), math.radians(-68)), "XYZ")
    # Screen-space diagonal pose (bottom-left pommel -> top-right head)
    root.rotation_euler = Euler((math.radians(8), math.radians(43), math.radians(0)), "XYZ")

    # Camera looking along +Y at origin
    cam_data = bpy.data.cameras.new("IconCamera")
    cam_data.lens = 95.0
    cam = bpy.data.objects.new("IconCamera", cam_data)
    scene.collection.objects.link(cam)
    cam.location = Vector((0.0, -1.82, 0.015))
    cam.rotation_euler = (Vector((0.0, 0.0, 0.015)) - cam.location).to_track_quat("-Z", "Y").to_euler()
    scene.camera = cam

    # Rich 3-point studio lighting + procedural metallic reflection world
    setup_studio_world(scene)
    # Warm key from upper-left-front (classic RPG inventory lighting)
    add_area_light("KeyLight", (-1.15, -1.35, 1.35), (0.0, 0.0, 0.05), energy=155.0, color=(1.0, 0.92, 0.78), size=0.95)
    # Cool rim from upper-right-back (crisp edge highlight against dark inventory slot)
    add_area_light("RimLight", (1.35, 0.85, 1.05), (0.0, 0.0, 0.05), energy=180.0, color=(0.76, 0.90, 1.0), size=0.75)
    # Soft warm fill from lower-right-front so underside socket & iron face read clearly
    add_area_light("FillLight", (0.95, -1.25, -0.75), (0.0, 0.0, 0.0), energy=48.0, color=(1.0, 0.86, 0.68), size=1.1)
    # Subtle back-left rim to separate the walnut handle silhouette on dark slate
    add_area_light("HandleRim", (-1.1, 0.7, -0.5), (-0.1, 0.0, -0.1), energy=75.0, color=(0.88, 0.92, 1.0), size=0.7)

    # Render settings: Cycles CPU, 512x512 RGBA transparent, denoised, AgX Punchy
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = 64
    scene.cycles.use_denoising = True
    scene.render.resolution_x = 512
    scene.render.resolution_y = 512
    scene.render.resolution_percentage = 100
    scene.render.film_transparent = True
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGBA"
    scene.render.image_settings.color_depth = "8"
    scene.render.filepath = str(OUT_PNG)

    # Punchy color management for rich gold & vibrant turquoise
    try:
        scene.view_settings.view_transform = "AgX"
        scene.view_settings.look = "AgX - Punchy"
    except Exception:
        pass
    scene.view_settings.exposure = 0.25

    bpy.ops.wm.save_as_mainfile(filepath=str(OUT_BLEND))
    bpy.ops.render.render(write_still=True)
    print(f"Rendered {OUT_PNG} and saved {OUT_BLEND}")


if __name__ == "__main__":
    main()
