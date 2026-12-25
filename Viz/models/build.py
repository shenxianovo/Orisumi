"""Models of the 3D page, exported to src/world/world.glb.

    blender -b -P models/build.py

One unit is five minutes along x. Blender's -y is the page's +z, towards the viewer. The page replaces every material by
name, so only the names matter here: yellow, white, dark, steel, glass, lamp, screen, leaf, sprout,
petal.
"""
import math
import os

import bmesh
import bpy

bpy.ops.wm.read_factory_settings(use_empty=True)
HERE = os.path.dirname(os.path.abspath(__file__))
materials = {}
SHADE = {"yellow": (0.93, 0.68, 0.0), "white": (0.88, 0.89, 0.9), "dark": (0.035, 0.04, 0.05), "steel": (0.4, 0.43, 0.46),
         "glass": (0.1, 0.16, 0.22), "lamp": (1, 0.95, 0.8), "screen": (0.02, 0.02, 0.025), "leaf": (0.06, 0.13, 0.03), "sprout": (0.2, 0.33, 0.08), "petal": (0.95, 0.95, 0.93)}


def material(name):
    if name not in materials:
        m = bpy.data.materials.new(name)
        m.use_nodes = True
        m.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (*SHADE[name], 1)
        materials[name] = m
    return materials[name]


class Part:
    """Meshes that end up as one object."""

    def __init__(self, name):
        self.name, self.pieces = name, []

    def add(self, mesh, paint, matrix=None, cut=0.0):
        o = bpy.data.objects.new("piece", mesh)
        bpy.context.scene.collection.objects.link(o)
        if matrix is not None:
            o.matrix_world = matrix
        if cut:
            b = o.modifiers.new("cut", "BEVEL")
            b.width, b.segments, b.limit_method = cut, 1, "ANGLE"
        o.data.materials.append(material(paint))
        self.pieces.append(o)
        return o

    def box(self, x, y, z, w, d, h, paint, cut=0.08, turn=(0, 0, 0)):
        """Centre in x and y, bottom in z; w along x, d along y, h up."""
        from mathutils import Euler, Matrix, Vector
        bm = bmesh.new()
        bmesh.ops.create_cube(bm, size=1)
        bmesh.ops.scale(bm, vec=(w, d, h), verts=bm.verts)
        mesh = bpy.data.meshes.new("box")
        bm.to_mesh(mesh)
        bm.free()
        at = Matrix.Translation(Vector((x, y, z + h / 2))) @ Euler(turn).to_matrix().to_4x4()
        return self.add(mesh, paint, at, min(cut, min(w, d, h) * 0.3))

    def rod(self, a, b, r, paint, sides=10):
        from mathutils import Matrix, Vector
        a, b = Vector(a), Vector(b)
        bm = bmesh.new()
        bmesh.ops.create_cone(bm, cap_ends=True, segments=sides, radius1=r, radius2=r, depth=(b - a).length)
        mesh = bpy.data.meshes.new("rod")
        bm.to_mesh(mesh)
        bm.free()
        turn = (b - a).to_track_quat("Z", "Y").to_matrix().to_4x4()
        return self.add(mesh, paint, Matrix.Translation((a + b) / 2) @ turn)

    def beam(self, a, b, w, d, paint, cut=0.05):
        """A square bar from a to b."""
        from mathutils import Matrix, Vector
        a, b = Vector(a), Vector(b)
        bm = bmesh.new()
        bmesh.ops.create_cube(bm, size=1)
        bmesh.ops.scale(bm, vec=(w, d, (b - a).length), verts=bm.verts)
        mesh = bpy.data.meshes.new("beam")
        bm.to_mesh(mesh)
        bm.free()
        turn = (b - a).to_track_quat("Z", "Y").to_matrix().to_4x4()
        return self.add(mesh, paint, Matrix.Translation((a + b) / 2) @ turn, cut)

    def shape(self, points, thick, paint, cut=0.04, matrix=None):
        """A flat outline in x and z, given thickness along y."""
        bm = bmesh.new()
        front = [bm.verts.new((x, -thick / 2, z)) for x, z in points]
        face = bm.faces.new(front)
        out = bmesh.ops.extrude_face_region(bm, geom=[face])
        bmesh.ops.translate(bm, vec=(0, thick, 0), verts=[v for v in out["geom"] if isinstance(v, bmesh.types.BMVert)])
        bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
        mesh = bpy.data.meshes.new("shape")
        bm.to_mesh(mesh)
        bm.free()
        return self.add(mesh, paint, matrix, cut)

    def done(self):
        bpy.ops.object.select_all(action="DESELECT")
        for o in self.pieces:
            o.select_set(True)
            bpy.context.view_layer.objects.active = o
        bpy.ops.object.convert(target="MESH")
        bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)
        bpy.ops.object.join()
        o = bpy.context.view_layer.objects.active
        o.name = o.data.name = self.name
        for p in o.data.polygons:
            p.use_smooth = False
        return o


# ---- the gantry: it stands at the present and lowers the newest piece ----
TOP = 12.4

tower = Part("tower")
for y in (-4.7, 4.9):
    # A carriage on wheels, on the rail beside the line.
    tower.box(0, y, 0.34, 5.6, 0.95, 0.8, "dark", 0.14)
    for x in (-2.35, 2.35):
        tower.box(x, y, 0.28, 1.15, 1.25, 1.05, "white", 0.16)
        for s in (-0.3, 0.3):
            tower.rod((x + s, y - 0.7, 0.3), (x + s, y + 0.7, 0.3), 0.3, "steel", 16)
    for s in (-1, 1):
        # Legs lean towards each other; the lower half is thicker.
        tower.beam((2.0 * s, y, 1.0), (1.05 * s, y, TOP), 0.62, 0.72, "yellow", 0.1)
        tower.beam((2.06 * s, y, 1.0), (1.72 * s, y, 5.0), 0.86, 0.96, "white", 0.14)
        # A pipe down its outer face, which steps out where the leg does.
        out = -1 if y < 0 else 1
        tower.beam((1.95 * s, y + 0.51 * out, 1.5), (1.66 * s, y + 0.51 * out, 5.06), 0.09, 0.09, "dark", 0)
        tower.beam((1.66 * s, y + 0.4 * out, 5.0), (1.32 * s, y + 0.4 * out, 9.2), 0.09, 0.09, "dark", 0)
        tower.box(1.66 * s, y + 0.45 * out, 4.99, 0.15, 0.2, 0.12, "dark", 0)
    tower.box(0, y, 5.0, 3.5, 0.6, 0.55, "dark", 0.1)
    tower.box(0, y, 8.7, 2.7, 0.5, 0.42, "yellow", 0.08)
    tower.rod((-1.55, y, 5.5), (1.2, y, 8.7), 0.1, "steel", 8)
    tower.rod((1.55, y, 5.5), (-1.2, y, 8.7), 0.1, "steel", 8)
# Between the front legs, what the arm hangs on.
tower.box(0, -4.7, 7.22, 2.72, 0.56, 0.5, "yellow", 0.08)
for x in (-0.62, 0.62):
    tower.box(x, -5.05, 7.34, 0.44, 0.3, 0.36, "dark", 0.05)
tower.box(0, -5.0, 8.38, 0.5, 0.3, 0.5, "dark", 0.05)
# Rungs up the outside of a far leg.
for k in range(14):
    z = 1.6 + k * 0.72
    x = 2.555 - (z - 1) * 0.085 if z < 5 else 2.375 - (z - 1) * 0.0833
    tower.rod((x, 4.62, z), (x, 5.18, z), 0.035, "dark", 6)

# The girder across the line: a box with recessed panels, a walkway and its machines.
tower.box(0, 0.1, TOP - 0.1, 2.7, 11.2, 1.5, "yellow", 0.2)
for s in (-1, 1):
    for k in range(6):
        tower.box(1.34 * s, -4.4 + k * 1.8, TOP + 0.2, 0.07, 1.36, 0.86, "dark", 0.03)
    for k in range(10):
        tower.rod((1.2 * s, -5.0 + k * 1.13, TOP + 1.4), (1.2 * s, -5.0 + k * 1.13, TOP + 2.2), 0.035, "dark", 6)
    tower.rod((1.2 * s, -5.0, TOP + 2.2), (1.2 * s, 5.2, TOP + 2.2), 0.04, "dark", 6)
    tower.rod((1.2 * s, -5.0, TOP + 1.8), (1.2 * s, 5.2, TOP + 1.8), 0.03, "dark", 6)
tower.box(0, 0.1, TOP + 1.38, 2.2, 10.6, 0.07, "steel", 0)
tower.box(0.1, 3.4, TOP + 1.44, 1.7, 2.2, 1.35, "white", 0.18)
tower.box(0.1, 3.4, TOP + 2.79, 1.1, 1.5, 0.18, "dark", 0.05)
for k in range(5):
    tower.box(-0.77, 2.8 + k * 0.3, TOP + 1.75, 0.06, 0.16, 0.75, "dark", 0)
tower.rod((-0.65, 0.9, TOP + 1.95), (0.85, 0.9, TOP + 1.95), 0.46, "steel", 20)
tower.box(-0.75, 0.9, TOP + 1.42, 0.3, 1.2, 0.9, "dark", 0.06)
tower.box(0.95, 0.9, TOP + 1.42, 0.3, 1.2, 0.9, "dark", 0.06)
# Mast.
tower.box(0, -4.1, TOP + 1.4, 0.75, 0.75, 1.0, "dark", 0.1)
tower.beam((0, -4.1, TOP + 2.2), (0, -4.1, TOP + 7.2), 0.36, 0.36, "yellow", 0.07)
tower.box(0, -4.1, TOP + 7.2, 0.62, 0.62, 0.36, "dark", 0.08)
tower.box(0, -4.1, TOP + 7.56, 0.3, 0.3, 0.42, "lamp", 0.07)
tower.rod((0, -4.1, TOP + 7.0), (0.0, 4.9, TOP + 1.4), 0.045, "dark", 6)
tower.done()

# A slab for the clock, on the near end of the girder.
sign = Part("sign")
sign.box(0, 0, 0, 10.4, 0.62, 3.7, "dark", 0.3)
sign.box(0, -0.31, 0.32, 9.6, 0.08, 3.06, "screen", 0.03)
sign.box(-4.2, 0.55, 0.4, 0.5, 0.8, 0.5, "steel", 0.05)
sign.box(4.2, 0.55, 0.4, 0.5, 0.8, 0.5, "steel", 0.05)
sign.box(0, 0, 3.7, 3.2, 0.4, 0.16, "yellow", 0.05)
sign.done()

# What travels under the girder, and what hangs from it. The page stretches the ropes.
trolley = Part("trolley")
trolley.box(0, 0, TOP - 0.85, 2.3, 3.0, 0.7, "dark", 0.12)
for y in (-1.1, 1.1):
    trolley.rod((-0.8, y, TOP - 1.0), (0.8, y, TOP - 1.0), 0.28, "steel", 16)
trolley.done()
spreader = Part("spreader")
spreader.box(0, 0, 0.12, 0.92, 4.5, 0.34, "yellow", 0.07)
spreader.box(0, 0, 0.46, 1.5, 1.5, 0.34, "dark", 0.07)
for y in (-2.1, 2.1):
    spreader.box(0, y, -0.1, 1.0, 0.32, 0.5, "dark", 0.05)
spreader.done()
rope = Part("rope")
for x in (-0.5, 0.5):
    for y in (-0.55, 0.55):
        rope.rod((x, y, 0), (x, y, 1), 0.035, "dark", 6)
rope.done()

# One length of the arm reaches over one lane, so the arm is as long as there are lanes.
PITCH = 3.6
arm = Part("arm")
for x in (-0.62, 0.62):
    arm.beam((x, 0, 0.12), (x, -PITCH, 0.12), 0.2, 0.2, "yellow", 0.04)
arm.beam((0, 0, 1.15), (0, -PITCH, 1.15), 0.22, 0.22, "yellow", 0.04)
for k in range(2):
    a, b, c = -k * PITCH / 2, -(k + 0.5) * PITCH / 2, -(k + 1) * PITCH / 2
    for x in (-0.62, 0.62):
        arm.rod((x, a, 0.12), (0, b, 1.15), 0.06, "yellow", 8)
        arm.rod((0, b, 1.15), (x, c, 0.12), 0.06, "yellow", 8)
    arm.rod((-0.62, c, 0.12), (0.62, c, 0.12), 0.06, "yellow", 8)
arm.box(0, -PITCH / 2, -0.28, 0.5, 0.9, 0.38, "dark", 0.06)
arm.box(0, -PITCH / 2, -0.36, 0.26, 0.6, 0.1, "lamp", 0.02)
arm.done()
# From where the legs hold it to the first lane.
ROOT = 1.0
root = Part("root")
for x in (-0.62, 0.62):
    root.beam((x, 0, 0.12), (x, ROOT, 0.12), 0.2, 0.2, "yellow", 0.04)
    root.rod((x, 0, 0.12), (0, ROOT, 1.15), 0.06, "yellow", 8)
root.beam((0, 0, 1.15), (0, ROOT, 1.15), 0.22, 0.22, "yellow", 0.04)
root.rod((-0.62, 0, 0.12), (0.62, 0, 0.12), 0.06, "yellow", 8)
root.rod((-0.98, ROOT, 0.12), (0.98, ROOT, 0.12), 0.12, "steel", 12)
root.done()
tip = Part("tip")
tip.box(0, -0.4, -0.05, 1.7, 0.9, 1.4, "dark", 0.14)
tip.box(0, -0.9, 0.2, 1.1, 0.12, 0.8, "yellow", 0.03)
tip.box(0, -0.4, 1.35, 0.26, 0.26, 0.34, "lamp", 0.05)
tip.done()

# ---- a staff to read the pulse against: 60, 90 and 120 beats ----
BEAT = 0.1  # height of one beat per minute; 40 is at LOW
LOW = 8.4
staff = Part("staff")
staff.box(0, 0, 0, 1.0, 1.0, 0.4, "dark", 0.1)
staff.box(0, 0, 0.4, 0.5, 0.5, 0.7, "white", 0.08)
staff.box(0, 0, 1.1, 0.17, 0.17, LOW + 90 * BEAT - 1.1, "white", 0.03)
for bpm in range(50, 131, 10):
    main = bpm in (60, 90, 120)
    staff.box(0.32 if main else 0.2, 0, LOW + (bpm - 40) * BEAT - 0.04, 0.62 if main else 0.3, 0.1, 0.08, "dark", 0)
staff.box(0, 0, LOW + 90 * BEAT, 0.3, 0.3, 0.3, "dark", 0.05)
staff.done()

# ---- and what is put on top of it to read stress against, up to 40, and blood oxygen, from 90 to 100 ----
CALM, TENSE = 16.8, 0.09  # the height of none, and of one more
THIN, BREATH = 20.9, 0.2  # of 90 percent, and of one more
FULL = THIN + 10 * BREATH
mast = Part("mast")
mast.box(0, 0, LOW + 90 * BEAT + 0.3, 0.17, 0.17, FULL - LOW - 90 * BEAT - 0.3, "white", 0.03)
for v in range(10, 41, 10):
    main = v in (20, 40)
    mast.box(0.32 if main else 0.2, 0, CALM + v * TENSE - 0.04, 0.62 if main else 0.3, 0.1, 0.08, "dark", 0)
mast.box(0, 0, CALM + 40 * TENSE + 0.25, 0.3, 0.3, 0.3, "dark", 0.05)
for v in range(90, 101):
    main = v in (95, 100)
    mast.box(0.32 if main else 0.2, 0, THIN + (v - 90) * BREATH - 0.04, 0.62 if main else 0.3, 0.1, 0.08, "dark", 0)
mast.box(0, 0, FULL, 0.3, 0.3, 0.3, "dark", 0.05)
mast.done()

# ---- small things a day leaves on the lanes; each stands on z = 0 and is about one unit wide ----
post = Part("post")  # X
w = 0.17
post.shape([(-0.5, 0.0), (-0.5 + w * 1.5, 0.0), (0.0, 0.42), (0.5 - w * 1.5, 0.0), (0.5, 0.0), (0.13, 0.55), (0.5, 1.1), (0.5 - w * 1.5, 1.1), (0.0, 0.68), (-0.5 + w * 1.5, 1.1), (-0.5, 1.1), (-0.13, 0.55)], 0.34, "yellow", 0.03)
post.done()

video = Part("video")  # a small screen with two aerials
video.box(0, 0, 0.1, 1.05, 0.42, 0.76, "white", 0.1)
video.box(0, -0.2, 0.2, 0.8, 0.06, 0.55, "screen", 0.03)
video.shape([(-0.11, 0.33), (0.17, 0.475), (-0.11, 0.62)], 0.05, "lamp", 0, __import__("mathutils").Matrix.Translation((0, -0.245, 0)))
video.rod((-0.12, 0, 0.84), (-0.36, 0, 1.14), 0.045, "white", 8)
video.rod((0.12, 0, 0.84), (0.36, 0, 1.14), 0.045, "white", 8)
video.box(-0.3, 0, 0, 0.16, 0.3, 0.12, "dark", 0.02)
video.box(0.3, 0, 0, 0.16, 0.3, 0.12, "dark", 0.02)
video.done()

# The control room under the clock. It looks back along the day, towards -x; there is glass all around, so it can be seen
# into from behind. The floor of the room is z = 0.
RL, RW, RH = 5.0, 4.0, 3.5
room = Part("room")
room.box(0, 0, -0.2, RL, RW, 0.2, "white", 0.06)
room.box(0, 0, 0, RL - 0.3, RW - 0.3, 0.02, "dark", 0)
# Only the back has a roof; over the desk there is glass, so that one can look in from above.
room.box(1.35, 0, RH, 2.6, RW + 0.24, 0.2, "white", 0.06)
room.box(1.35, 0, RH - 0.05, 2.3, RW - 0.2, 0.06, "white", 0)
for y in (-1, 1):
    room.box(-1.24, y * (RW / 2 - 0.05), RH, 2.6, 0.14, 0.1, "white", 0.03)
room.box(-RL / 2 + 0.03, 0, RH, 0.14, RW, 0.1, "white", 0.03)
room.box(-RL / 2 + 0.05, 0, 0, 0.1, RW, 0.86, "white", 0.03)
for s in (-1, 1):
    room.box(0, s * (RW / 2 - 0.05), 0, RL, 0.1, 0.62, "white", 0.03)
    room.box(0, s * (RW / 2 - 0.12), 0, RL - 0.3, 0.05, 0.62, "dark", 0)
    room.box(s * (RL / 2 - 0.05), 0, RH - 0.12, 0.1, RW, 0.12, "dark", 0.02)
    room.box(0, s * (RW / 2 - 0.05), RH - 0.12, RL, 0.1, 0.12, "dark", 0.02)
    for x in (-RL / 2 + 0.05, RL / 2 - 0.05):
        room.box(x, s * (RW / 2 - 0.05), 0, 0.1, 0.1, RH, "dark", 0.02)
# The desk under the front window.
room.box(-1.3, 0, 0.96, 2.15, RW - 0.36, 0.08, "white", 0.02)
room.box(-1.95, 0, 0, 0.8, RW - 0.4, 0.96, "dark", 0.02)
room.done()
# What it stands on: two beams from the front legs, and struts below them.
bracket = Part("bracket")
for x in (-1.25, 1.25):
    bracket.beam((x, -4.75, 8.42), (x, -10.0, 8.42), 0.26, 0.26, "yellow", 0.05)
    bracket.beam((x * 1.18, -4.95, 6.1), (x, -8.4, 8.36), 0.18, 0.18, "yellow", 0.04)
for y in (-6.2, -9.7):
    bracket.box(0, y, 8.3, 3.4, 0.24, 0.24, "dark", 0.04)
bracket.done()
monitor = Part("monitor")
monitor.box(0, 0.045, 0.06, 1.34, 0.07, 0.86, "dark", 0.02)
monitor.box(0, 0.1, 0, 0.16, 0.06, 0.3, "steel", 0.01)
monitor.box(0, 0.06, 0, 0.5, 0.3, 0.03, "steel", 0.01)
monitor.done()
phone = Part("phone")
phone.box(0, 0, 0, 0.3, 0.62, 0.035, "dark", 0.015)
phone.done()
visor = Part("visor")
visor.box(0, -0.02, 0.02, 0.72, 0.2, 0.36, "white", 0.09)
visor.box(0, 0.12, 0.05, 0.56, 0.14, 0.3, "dark", 0.05)
for s in (-1, 1):
    ring = [(0.33, 0.06), (0.39, 0.3), (0.32, 0.56), (0.14, 0.72), (0.0, 0.75)]
    for (x0, y0), (x1, y1) in zip(ring, ring[1:]):
        visor.beam((s * x0, y0, 0.2), (s * x1, y1, 0.22), 0.05, 0.14, "steel", 0.015)
visor.beam((0, 0.06, 0.36), (0, 0.38, 0.52), 0.12, 0.03, "steel", 0.01)
visor.beam((0, 0.38, 0.52), (0, 0.74, 0.28), 0.12, 0.03, "steel", 0.01)
visor.done()
# A screen that stands on its edge.
console = Part("console")
console.box(0, 0.04, 0.03, 0.6, 0.06, 1.02, "dark", 0.02)
console.box(0, 0.12, 0, 0.36, 0.26, 0.03, "steel", 0.01)
console.done()

# What the palm of a hand lies on; its two buttons are blocks of their own before it.
mouse = Part("mouse")
from mathutils import Matrix
side = [(1.36, 0.0), (1.4, 0.7), (1.33, 1.4), (1.12, 2.0), (0.74, 2.42), (0.26, 2.6)]
mouse.shape([*side, *[(-x, z) for x, z in reversed(side)]], 0.8, "white", 0.26, Matrix.Translation((0, 0, 0.4)) @ Matrix.Rotation(math.pi / 2, 4, "X"))
mouse.done()

fetch = Part("fetch")  # a download
fetch.shape([(-0.16, 1.15), (0.16, 1.15), (0.16, 0.68), (0.46, 0.68), (0.0, 0.2), (-0.46, 0.68), (-0.16, 0.68)], 0.34, "steel", 0.03)
fetch.box(0, 0, 0, 1.0, 0.4, 0.13, "dark", 0.03)
fetch.done()

mark = Part("mark")  # a bookmark
mark.shape([(-0.32, 0.0), (0.0, 0.3), (0.32, 0.0), (0.32, 1.15), (-0.32, 1.15)], 0.24, "steel", 0.03)
mark.done()

# ---- what grows while nobody is at a computer ----
from random import Random

dice = Random(7)


def blade(part, x, y, h, w, lean, way, paint):
    """A leaf in three pieces, bending over towards its tip."""
    bm = bmesh.new()
    side = (-math.sin(way), math.cos(way))
    rows = []
    for t, k in ((0, 1.0), (0.45, 0.82), (0.8, 0.45)):
        out = lean * t * t
        cx, cy, cz = x + math.cos(way) * out, y + math.sin(way) * out, h * (t - 0.12 * t * t)
        rows.append([bm.verts.new((cx + side[0] * w * k * s, cy + side[1] * w * k * s, cz)) for s in (-0.5, 0.5)])
    tip = bm.verts.new((x + math.cos(way) * lean, y + math.sin(way) * lean, h * 0.9))
    for a, b in zip(rows, rows[1:]):
        bm.faces.new((a[0], a[1], b[1], b[0]))
    bm.faces.new((rows[-1][0], rows[-1][1], tip))
    mesh = bpy.data.meshes.new("blade")
    bm.to_mesh(mesh)
    bm.free()
    part.add(mesh, paint)


for name, count, low, high in (("grass", 13, 0.45, 1.0), ("tall", 11, 0.8, 1.5)):
    tuft = Part(name)
    for k in range(count):
        way, r = dice.uniform(0, math.tau), dice.uniform(0, 0.42)
        blade(tuft, math.cos(way) * r, math.sin(way) * r, dice.uniform(low, high), dice.uniform(0.09, 0.15), dice.uniform(0.15, 0.5), way + dice.uniform(-0.6, 0.6), "sprout" if k % 3 == 0 else "leaf")
    if name == "tall":  # white flowers on bare stems
        for x, y, h in ((-0.16, 0.1, 1.75), (0.2, -0.12, 2.1), (0.05, 0.26, 1.45)):
            tuft.rod((x, y, 0), (x + 0.05, y, h), 0.022, "leaf", 5)
            for k in range(3):
                way = k * math.tau / 3 + x * 9
                bm = bmesh.new()
                c, s = math.cos(way), math.sin(way)
                base = bm.verts.new((x + 0.05, y, h - 0.02))
                left = bm.verts.new((x + 0.05 + c * 0.12 - s * 0.09, y + s * 0.12 + c * 0.09, h + 0.17))
                right = bm.verts.new((x + 0.05 + c * 0.12 + s * 0.09, y + s * 0.12 - c * 0.09, h + 0.17))
                end = bm.verts.new((x + 0.05 + c * 0.26, y + s * 0.26, h + 0.3))
                bm.faces.new((base, left, end, right))
                mesh = bpy.data.meshes.new("petal")
                bm.to_mesh(mesh)
                bm.free()
                tuft.add(mesh, "petal")
    tuft.done()

for o in bpy.data.objects:
    print(o.name, len(o.data.polygons))
bpy.ops.export_scene.gltf(filepath=os.path.join(HERE, "..", "src", "world", "world.glb"), export_format="GLB", export_yup=True, export_apply=True, export_normals=True, export_texcoords=False)
