# SPDX-License-Identifier: GPL-3.0-or-later
"""Rhinder: shows the model that is open in Rhino 9, live, in Blender.

One way (Rhino -> Blender), on this computer only. A background thread reads the
connection; Blender data is only ever touched from a timer on the main thread.
"""
import json
import os
import queue
import socket
import struct
import threading
import time

import bpy
import bpy.utils.previews
import numpy as np
from bpy.app.handlers import persistent
from mathutils import Matrix, Vector

HOST, PORT = "127.0.0.1", 47825
GREETING = b"rhino-blender-link/1\n"
TICK = 0.05         # seconds between checks
BUDGET = 0.04       # seconds of work per check, so Blender stays responsive


# ---- connection (background thread) -------------------------------------------

class Session(threading.Thread):
    def __init__(self):
        super().__init__(daemon=True, name="Rhinder")
        self.stop = threading.Event()
        self.sock = None
        self.inbox = queue.Queue(maxsize=256)
        self.need_hello = False
        self.connected = False
        self.mode = None        # latest mode from Rhino; None with older Rhino plugins
        self.cam = None         # latest camera from Rhino
        self.cam_on = True      # what Rhino was last told about the camera
        self.update_next = False

    def run(self):
        while not self.stop.is_set():
            try:
                s = socket.create_connection((HOST, PORT), timeout=2)
            except OSError:
                self.stop.wait(1.5)
                continue
            try:
                s.settimeout(15)    # Rhino pings every 2 seconds
                s.sendall(GREETING)
                self.inbox = queue.Queue(maxsize=256)
                self.mode = self.cam = None
                self.cam_on = True
                self.sock = s
                self.need_hello = self.connected = True
                inbox = self.inbox
                while not self.stop.is_set():
                    hl, bl = struct.unpack("<ii", self._read(s, 8))
                    head = json.loads(bytes(self._read(s, hl)))
                    body = self._read(s, bl) if bl else b""
                    if head["t"] == "ping":
                        continue
                    if head["t"] in ("mode", "cam"):    # only the newest one matters
                        setattr(self, head["t"], head)
                        continue
                    while not self.stop.is_set():
                        try:
                            inbox.put((head, body), timeout=0.5)
                            break
                        except queue.Full:
                            pass
            except (OSError, ValueError, struct.error):
                pass
            self.connected = False
            self.sock = None
            s.close()
            self.stop.wait(1.0)

    @staticmethod
    def _read(s, n):
        buf = bytearray(n)
        view, got = memoryview(buf), 0
        while got < n:
            k = s.recv_into(view[got:])
            if not k:
                raise OSError("closed")
            got += k
        return buf

    def send(self, data):
        s = self.sock
        if s:
            try:
                s.sendall(data)
            except OSError:
                pass

    def close(self):
        self.stop.set()
        s = self.sock
        if s:
            try:
                s.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass


class State:
    session = None
    status = "Not connected"
    root_key = None
    last_cam = None
    last_mode = None
    count = None        # linked objects after the last complete update
    resume = ""         # status to return to after a pause
    rendering = False
    last_repair = 0.0
    problems = 0


# ---- finding linked data --------------------------------------------------------

def linked_roots():
    return [c for c in bpy.data.collections if "rhino_doc" in c]


def find_root(key):
    return next((c for c in linked_roots() if c["rhino_doc"] == key), None) if key else None


def owners(root):
    """Rhino id -> object. Copies the user made in Blender are left out."""
    found = {}
    for o in root.all_objects:
        rid = o.get("rhino_id")
        if rid is None:
            continue
        other = found.get(rid)
        if other is None or (o.get("rhino_name") == o.name and other.get("rhino_name") != other.name):
            found[rid] = o
    return found



def what_we_have():
    have = {}
    for root in linked_roots():
        have[root["rhino_doc"]] = {
            rid: [o.data["rhino_geo"], o.get("rhino_head", "")]
            for rid, o in owners(root).items()
            if o.data is not None and "rhino_geo" in o.data}
    return have


# ---- applying messages ------------------------------------------------------------

class Apply:
    """Applies a run of messages. Lookups are rebuilt for every run, so nothing goes
    stale after an undo or when a file is opened."""

    def __init__(self):
        self.root = find_root(State.root_key)
        self.objects = owners(self.root) if self.root else {}
        self.meshes = {m["rhino_geo"]: m for m in bpy.data.meshes if "rhino_geo" in m}
        self.materials = {m["rhino_key"]: m for m in bpy.data.materials if "rhino_key" in m}
        self.layers = {}
        self.gone = []      # objects to remove
        self.loose = []     # meshes to remove if nothing uses them any more

    def discard(self, o):
        self.gone.append(o)
        if o.data is not None and "rhino_geo" in o.data:
            self.loose.append(o.data)

    def finish(self):
        """Remove everything at once: one by one, Blender scans the whole file each time."""
        if self.gone:
            bpy.data.batch_remove(self.gone)
            self.gone = []
        unused = {m for m in self.loose if m.users == 0}
        self.loose = []
        if unused:
            self.meshes = {k: m for k, m in self.meshes.items() if m not in unused}
            bpy.data.batch_remove(unused)

    def handle(self, h, body):
        fn = getattr(self, "on_" + h["t"], None)
        if fn:
            fn(h, body)

    def on_begin(self, h, _):
        key = h["doc"]
        root = find_root(key)
        if root is None and h.get("prev"):
            root = find_root(h["prev"])
            if root is not None:
                root["rhino_doc"] = key
                root.name = "Rhino: " + h["title"]
        if root is None:
            root = bpy.data.collections.new("Rhino: " + h["title"])
            root["rhino_doc"] = key
        top = bpy.context.scene.collection
        if root.name not in top.children and root not in list(top.children_recursive):
            top.children.link(root)
        State.root_key = key
        self.finish()
        self.__init__()
        # Another Rhino file stays in the Blender file, but out of the way.
        for other in linked_roots():
            if other == root:
                if other.pop("rhino_set_aside", None):
                    other.hide_viewport = other.hide_render = False
            elif not other.all_objects:
                self.prune(other)
                bpy.data.collections.remove(other)
            elif not other.hide_viewport:
                other["rhino_set_aside"] = True
                other.hide_viewport = other.hide_render = True
        ids = set(h["ids"])
        for rid in [r for r in self.objects if r not in ids]:
            self.discard(self.objects.pop(rid))
        self.finish()
        State.status = "Receiving..."

    def on_geo(self, h, body):
        if h["geo"] in self.meshes:
            return
        nv, nf = h["nv"], h["nf"]
        at = 0

        def take(kind, n):
            nonlocal at
            a = np.frombuffer(body, dtype=kind, count=n, offset=at)
            at += n * 4
            return a

        co, no = take("<f4", nv * 3), take("<f4", nv * 3)
        uv = take("<f4", nv * 2) if h["uv"] else None
        quads, slots = take("<i4", nf * 4).reshape(nf, 4), take("<i4", nf)
        is_quad = quads[:, 2] != quads[:, 3]
        keep = np.ones((nf, 4), dtype=bool)
        keep[:, 3] = is_quad
        loops = quads[keep]
        starts = np.zeros(nf, dtype=np.int32)
        np.cumsum(np.where(is_quad, 4, 3)[:-1], out=starts[1:])

        me = bpy.data.meshes.new("Rhino")
        me.vertices.add(nv)
        me.vertices.foreach_set("co", co)
        me.loops.add(len(loops))
        me.loops.foreach_set("vertex_index", loops)
        me.polygons.add(nf)
        me.polygons.foreach_set("loop_start", starts)
        me.polygons.foreach_set("material_index", slots)
        me.polygons.foreach_set("use_smooth", np.ones(nf, dtype=bool))
        if uv is not None:
            me.uv_layers.new(name="UVMap").uv.foreach_set("vector", uv.reshape(nv, 2)[loops].ravel())
        me.update(calc_edges=True)
        me.validate()
        if len(me.vertices) == nv:
            me.normals_split_custom_set_from_vertices(no.reshape(nv, 3))
        for key in h["mats"]:
            me.materials.append(self.materials.get(key))
        me["rhino_geo"] = h["geo"]
        me["rhino_mats"] = "|".join(h["mats"])
        self.meshes[h["geo"]] = me

    def on_obj(self, h, _):
        me = self.meshes.get(h["geo"])
        if me is None or self.root is None:
            repair()
            return
        o = self.objects.get(h["id"])
        if o is None:
            o = bpy.data.objects.new(h["name"], me)
            o["rhino_id"] = h["id"]
            self.objects[h["id"]] = o
        elif o.data != me:
            old = o.data
            # Keep materials the user swapped in Blender while Rhino's own are unchanged.
            if old is not None and me.users == 0 and old.get("rhino_mats") == me["rhino_mats"]:
                for i in range(min(len(old.materials), len(me.materials))):
                    me.materials[i] = old.materials[i]
            o.data = me
            if old is not None and "rhino_geo" in old:
                self.loose.append(old)
        if o.get("rhino_src_name") != h["name"]:
            o.name = h["name"]
            o["rhino_src_name"] = h["name"]
            o["rhino_name"] = o.name
        if o.get("rhino_head") == "hidden":
            o.hide_viewport = o.hide_render = False
        m = h.get("m")
        o.matrix_world = Matrix((m[0:4], m[4:8], m[8:12], m[12:16])) if m else Matrix()
        o["rhino_head"] = h["head"]
        self.put_on_layer(o, h["layer"])

    def on_hide(self, h, _):
        o = self.objects.get(h["id"])
        if o is not None:
            o.hide_viewport = o.hide_render = True
            o["rhino_head"] = "hidden"

    def on_del(self, h, _):
        o = self.objects.pop(h["id"], None)
        if o is not None:
            self.discard(o)

    def on_mat(self, h, _):
        mat = self.materials.get(h["key"])
        if mat is None:
            mat = bpy.data.materials.new(h["name"])
            mat["rhino_key"] = h["key"]
            self.materials[h["key"]] = mat
        if mat.get("rhino_hash") != h["hash"]:
            if mat.get("rhino_src_name") != h["name"]:
                mat.name = h["name"]
                mat["rhino_src_name"] = h["name"]
            set_material(mat, h)
            mat["rhino_hash"] = h["hash"]


    def on_end(self, h, _):
        self.finish()
        if self.root:
            self.prune(self.root)
        State.count = h["count"]
        show_ready()

    def put_on_layer(self, o, path):
        target = self.layers.get(path)
        if target is None:
            target, full = self.root, ""
            for part in path.split("::"):
                full = full + "::" + part if full else part
                child = next((c for c in target.children if c.get("rhino_layer") == full), None)
                if child is None:
                    child = bpy.data.collections.new(part)
                    child["rhino_layer"] = full
                    target.children.link(child)
                target = child
            self.layers[path] = target
        current = [c for c in o.users_collection if "rhino_layer" in c]
        if current == [target]:
            return
        for c in current:
            c.objects.unlink(o)
        target.objects.link(o)

    def prune(self, coll):
        """Remove layer collections that are completely empty."""
        for c in list(coll.children):
            self.prune(c)
            if "rhino_layer" in c and not c.objects and not c.children:
                bpy.data.collections.remove(c)
        self.layers.clear()


def linear(c):
    return [x / 12.92 if x <= 0.04045 else ((x + 0.055) / 1.055) ** 2.4 for x in (max(0.0, v) for v in c)]


def set_material(mat, h):
    if mat.node_tree is None:
        mat.use_nodes = True
    tree = mat.node_tree
    bsdf = next((n for n in tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
    if bsdf is None:
        return      # replaced by the user: leave it alone
    color = linear(h["color"]) + [1.0]
    inp = bsdf.inputs
    inp["Base Color"].default_value = color
    inp["Metallic"].default_value = h["metallic"]
    inp["Roughness"].default_value = h["roughness"]
    inp["IOR"].default_value = max(1.0, h["ior"])
    inp["Transmission Weight"].default_value = 1.0 - h["opacity"]
    glow = linear(h["emission"])
    inp["Emission Color"].default_value = glow + [1.0]
    inp["Emission Strength"].default_value = 1.0 if max(glow) > 0 else 0.0
    mat.diffuse_color = color[:3] + [max(0.15, h["opacity"])]
    mat.metallic, mat.roughness = h["metallic"], h["roughness"]

    for n in [n for n in tree.nodes if n.get("rhino_link")]:
        tree.nodes.remove(n)
    if h.get("tex"):
        try:
            img = bpy.data.images.load(h["tex"], check_existing=True)
        except RuntimeError:
            return
        t = tree.nodes.new("ShaderNodeTexImage")
        t.image, t.location = img, (-320, 300)
        mp = tree.nodes.new("ShaderNodeMapping")
        mp.location = (-520, 300)
        mp.inputs["Scale"].default_value = (h["repeat"][0], h["repeat"][1], 1)
        mp.inputs["Location"].default_value = (h["offset"][0], h["offset"][1], 0)
        co = tree.nodes.new("ShaderNodeTexCoord")
        co.location = (-720, 300)
        for n in (t, mp, co):
            n["rhino_link"] = True
        tree.links.new(co.outputs["UV"], mp.inputs["Vector"])
        tree.links.new(mp.outputs["Vector"], t.inputs["Vector"])
        tree.links.new(t.outputs["Color"], inp["Base Color"])


def set_camera(h):
    scene = bpy.context.scene
    cam = next((o for o in scene.objects if o.get("rhino_camera")), None)
    if cam is None:
        data = bpy.data.cameras.new("Rhino Camera")
        data.sensor_fit = "HORIZONTAL"
        data.clip_end = 10000
        cam = bpy.data.objects.new("Rhino Camera", data)
        cam["rhino_camera"] = True
        scene.collection.objects.link(cam)
        scene.camera = cam
    d, up = Vector(h["dir"]), Vector(h["up"])
    x = d.cross(up).normalized()
    y = x.cross(d).normalized()
    m = Matrix((x, y, -d)).transposed().to_4x4()
    m.translation = Vector(h["loc"])
    cam.matrix_world = m
    cam.data.angle = h["hfov"]


# ---- timer --------------------------------------------------------------------------

def is_live():
    mode = State.session.mode if State.session else None
    return mode is None or mode["live"]


def show_ready():
    State.status = "%s: %d objects" % ("Live" if is_live() else "Manual", State.count)


def follow_camera(s):
    follow = bpy.context.window_manager.rhinder_camera
    if s.mode and s.cam_on != follow:
        s.cam_on = follow
        s.send(b"!camera on\n" if follow else b"!camera off\n")
    cam = s.cam
    if cam is not None and cam is not State.last_cam and not State.rendering and bpy.context.mode == "OBJECT":
        State.last_cam = cam
        if follow:
            set_camera(cam)


def repair():
    """Something is missing here: compare notes with Rhino again."""
    if State.session and time.monotonic() - State.last_repair > 2:
        State.last_repair = time.monotonic()
        State.session.need_hello = True


def drain(budget=BUDGET):
    s = State.session
    if s is None:
        return
    if s.need_hello:
        s.need_hello = False
        s.send(json.dumps(what_we_have()).encode() + b"\n")
        if s.update_next and s.mode:
            s.send(b"!update\n")
        s.update_next = False
    if s.inbox.empty() or State.rendering:
        return
    if bpy.context.mode != "OBJECT":
        if not State.status.startswith("Paused"):
            State.resume = State.status
            State.status = "Paused: switch to Object Mode"
        return
    if State.status.startswith("Paused"):
        State.status = State.resume
    began = time.perf_counter()
    work = Apply()
    start = time.perf_counter()
    # In a big model the lookups take a while: always spend at least twice that on updates.
    budget = max(budget, 2 * (start - began))
    while time.perf_counter() - start < budget:
        try:
            h, body = s.inbox.get_nowait()
        except queue.Empty:
            break
        try:
            work.handle(h, body)
        except Exception as ex:
            State.problems += 1
            print("Rhinder: could not apply '%s': %r" % (h.get("t"), ex))
    work.finish()


def tick():
    s = State.session
    if s is None:
        return None
    before = State.status
    if not s.connected:
        State.status = "Waiting for Rhino (type Rhinder there)"
    elif State.status.startswith("Waiting"):
        State.status = "Connected"
    try:
        drain()
        if s.connected:
            follow_camera(s)
        if s.mode is not State.last_mode:
            State.last_mode = s.mode
            if State.status.startswith(("Live:", "Manual:")):
                show_ready()
            redraw()
    except Exception as ex:
        State.problems += 1
        print("Rhinder:", repr(ex))
    if State.status != before:
        redraw()
    return TICK


def redraw():
    for w in bpy.context.window_manager.windows:
        for a in w.screen.areas:
            if a.type == "VIEW_3D":
                a.tag_redraw()


def start():
    stop()
    State.session = Session()
    State.status = "Waiting for Rhino (type Rhinder there)"
    State.problems = 0
    State.session.start()
    if not bpy.app.timers.is_registered(tick):
        bpy.app.timers.register(tick, persistent=True)


def stop():
    if State.session:
        State.session.close()
    State.session = None
    State.status = "Not connected"
    if bpy.app.timers.is_registered(tick):
        bpy.app.timers.unregister(tick)


@persistent
def on_data_replaced(*_):
    # Undo, redo or another file: what Blender holds has changed.
    if State.session:
        State.session.need_hello = True


@persistent
def on_render_start(*_):
    State.rendering = True


@persistent
def on_render_end(*_):
    State.rendering = False


# ---- interface ------------------------------------------------------------------------

class RHINDER_OT_connect(bpy.types.Operator):
    bl_idname = "rhinder.connect"
    bl_label = "Connect"
    bl_description = "Show the model that is open in Rhino and keep it up to date"

    def execute(self, context):
        start()
        return {"FINISHED"}


class RHINDER_OT_disconnect(bpy.types.Operator):
    bl_idname = "rhinder.disconnect"
    bl_label = "Disconnect"
    bl_description = "Stop updating. The objects stay in Blender"

    def execute(self, context):
        stop()
        return {"FINISHED"}


class RHINDER_OT_rebuild(bpy.types.Operator):
    bl_idname = "rhinder.rebuild"
    bl_label = "Rebuild from Rhino"
    bl_description = "Fetch every linked mesh again, replacing mesh edits made in Blender. Materials are kept"

    def execute(self, context):
        if State.session is None or not State.session.connected:
            self.report({"WARNING"}, "Not connected to Rhino")
            return {"CANCELLED"}
        for m in bpy.data.meshes:
            if "rhino_geo" in m:
                m["rhino_geo"] = "old"
        State.session.update_next = True
        State.session.need_hello = True
        return {"FINISHED"}


class RHINDER_OT_update(bpy.types.Operator):
    bl_idname = "rhinder.update"
    bl_label = "Update Now"
    bl_description = "Bring in everything that changed in Rhino since the last update"

    @classmethod
    def poll(cls, context):
        return State.session is not None and State.session.connected and not is_live()

    def execute(self, context):
        State.session.send(b"!update\n")
        return {"FINISHED"}


class RHINDER_PT_panel(bpy.types.Panel):
    bl_label = "Rhinder"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Rhinder"

    def draw_header(self, context):
        if ICONS:
            self.layout.label(text="", icon_value=ICONS["logo"].icon_id)

    def draw(self, context):
        col = self.layout.column()
        on = State.session is not None
        if ICONS and not on:
            col.template_icon(icon_value=ICONS["logo"].icon_id, scale=4)
        col.label(text=State.status, icon="LINKED" if on else "UNLINKED")
        if State.problems:
            col.label(text="%d updates failed, see console" % State.problems, icon="ERROR")
        col.operator("rhinder.disconnect" if on else "rhinder.connect")
        col.separator()
        mode = State.session.mode if on and State.session.connected else None
        if mode:
            col.row().prop(context.window_manager, "rhinder_mode", expand=True)
            if not mode["live"]:
                n = mode["waiting"]
                col.label(text="%d changed object%s waiting" % (n, "" if n == 1 else "s") if n
                          else "Other changes waiting" if mode["other"] else "Up to date",
                          icon="INFO" if n or mode["other"] else "CHECKMARK")
                big = col.row()
                big.scale_y = 1.5
                big.operator("rhinder.update", icon="FILE_REFRESH")
            col.separator()
        elif State.status.startswith("Live"):
            col.label(text="Restart Rhino to use Manual mode", icon="INFO")
        col.prop(context.window_manager, "rhinder_camera")
        row = col.row()
        row.enabled = on
        row.operator("rhinder.rebuild")


def camera_toggled(self, _context):
    # Newer Rhino plugins send the current view as soon as the switch goes on.
    s = State.session
    if self.rhinder_camera and State.last_cam and not (s and s.mode):
        set_camera(State.last_cam)


def set_mode(_self, value):
    if State.session:
        State.session.send(b"!manual\n" if value else b"!live\n")


CLASSES = (RHINDER_OT_connect, RHINDER_OT_disconnect, RHINDER_OT_rebuild, RHINDER_OT_update,
           RHINDER_PT_panel)
ICONS = None    # the logo, loaded in register()

HANDLERS = (("undo_post", on_data_replaced), ("redo_post", on_data_replaced), ("load_post", on_data_replaced),
            ("render_init", on_render_start), ("render_complete", on_render_end), ("render_cancel", on_render_end))


def register():
    global ICONS
    ICONS = bpy.utils.previews.new()
    ICONS.load("logo", os.path.join(os.path.dirname(__file__), "icon.png"), "IMAGE")
    for c in CLASSES:
        bpy.utils.register_class(c)
    bpy.types.WindowManager.rhinder_camera = bpy.props.BoolProperty(
        name="Follow Rhino Camera", default=True, update=camera_toggled,
        description="Keep the 'Rhino Camera' object on Rhino's perspective view. Press Numpad 0 to look through it")
    # Rhino keeps the mode, so both programs always show the same one.
    bpy.types.WindowManager.rhinder_mode = bpy.props.EnumProperty(
        name="Updates", get=lambda _self: 0 if is_live() else 1, set=set_mode,
        items=(("LIVE", "Live", "Follow every change in Rhino"),
               ("MANUAL", "Manual", "Change nothing here until you press Update Now")))
    for name, fn in HANDLERS:
        getattr(bpy.app.handlers, name).append(fn)


def unregister():
    global ICONS
    stop()
    for name, fn in HANDLERS:
        if fn in getattr(bpy.app.handlers, name):
            getattr(bpy.app.handlers, name).remove(fn)
    del bpy.types.WindowManager.rhinder_camera
    del bpy.types.WindowManager.rhinder_mode
    for c in reversed(CLASSES):
        bpy.utils.unregister_class(c)
    bpy.utils.previews.remove(ICONS)
    ICONS = None
