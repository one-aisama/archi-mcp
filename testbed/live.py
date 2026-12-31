"""The built server used the way an agent uses it: every tool, first without Revit, then in a running one.

python testbed/live.py                  what needs no Revit: the guide, drawings, documents, the service for the network
python testbed/live.py --revit          and a small house in the running Revit, in a new file that is closed at the end

ARCHI_EXE names the program, by default target/debug/archi. ARCHI_REVIT names the Revit when several are running.
Files and pictures stay in testbed/out.
"""
import base64, json, os, secrets, shutil, subprocess, sys, time

sys.stdout.reconfigure(encoding="utf-8")
HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "out")
EXE = os.environ.get("ARCHI_EXE") or os.path.join(HERE, "..", "target", "debug", "archi" + (".exe" if os.name == "nt" else ""))
failed, count = [], 0


def said(reply):
    """All words of a reply; a picture in it is only counted."""
    return json.dumps(reply, ensure_ascii=False, default=len)


def ok(what, cond, more=""):
    global count
    count += 1
    if not cond:
        failed.append(what)
    print(("  ok   " if cond else "  FAIL ") + what + ("" if cond else "  " + said(more)[:1500]), flush=True)
    return cond


class Mcp:
    """One JSON object per line in both directions."""

    def __init__(self, *words, **env):
        self.p = subprocess.Popen([EXE, *words], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env={**os.environ, **env})
        self.number = 0
        self.hello = self.ask("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "live", "version": "1"}})
        self.send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def send(self, message):
        self.p.stdin.write((json.dumps(message, ensure_ascii=False) + "\n").encode())
        self.p.stdin.flush()

    def ask(self, method, params):
        self.number += 1
        self.send({"jsonrpc": "2.0", "id": self.number, "method": method, "params": params})
        while True:
            line = self.p.stdout.readline()
            if not line:
                raise SystemExit("the server is gone")
            reply = json.loads(line)
            if reply.get("id") == self.number:
                return reply["result"] if "result" in reply else {"failed": reply["error"]}

    def tool(self, name, **arguments):
        """The data of one reply. `error` in it means a refusal, `png` is the picture that came with it."""
        result = self.ask("tools/call", {"name": name, "arguments": arguments})
        if "failed" in result:
            return result
        data = result["structuredContent"]
        fair = json.loads(next(c["text"] for c in result["content"] if c["type"] == "text")) == data and "missing" in data and "next" in data
        if not fair or result.get("isError", False) != ("error" in data):
            ok(f"the reply of {name} keeps the rules of all replies", False, data)
        image = next((c["data"] for c in result["content"] if c["type"] == "image"), "")
        return {**data, "png": base64.b64decode(image)}

    def stop(self):
        self.p.stdin.close()
        return self.p.wait(timeout=20)


def code(data):
    return data.get("error", {}).get("code")


def keep(name, data):
    """The picture of a reply, for a person to look at."""
    with open(os.path.join(OUT, name), "wb") as f:
        f.write(data.get("png", b""))
    return data.get("png", b"").startswith(b"\x89PNG")


def without_revit(mcp):
    print("the server and its guide")
    tools = mcp.ask("tools/list", {})["tools"]
    ok("ten tools", len(tools) == 10, [t["name"] for t in tools])
    ok("those that change something say so", [t["name"] for t in tools if not t["annotations"]["readOnlyHint"]] == ["revit_file", "revit_run", "document"], tools)
    start = mcp.tool("archi_guide")
    ok("the guide begins with the order of work", "revit_status" in said(start), start)
    topics = next(t for t in tools if t["name"] == "archi_guide")["inputSchema"]["properties"]["topic"]["enum"]
    whole = [t for t in topics if "error" not in (r := mcp.tool("archi_guide", topic=t)) and "cut" not in r]
    ok(f"all {len(topics)} topics come whole", whole == topics, whole)
    ok("the same guide as resources", len(mcp.ask("resources/list", {})["resources"]) >= len(topics))

    print("drawings")
    plan = os.path.join(HERE, "drawings", "plan.dxf")
    seen = mcp.tool("drawing_read", path=plan)
    names = [l["name"] for l in seen["layers"]]
    ok("the overview names the layers", len(names) > 1, seen)
    walls, openings = [n for n in names if "wall" in n.lower()], [n for n in names if any(w in n.lower() for w in ("door", "window", "opening"))]
    read = mcp.tool("drawing_read", path=plan, wall_layers=walls, opening_layers=openings)
    ok("walls and openings are read", any(w.get("openings") for w in read.get("walls", [])), read)
    ok("the picture shows them", keep("drawing.png", mcp.tool("drawing_view", path=plan, wall_layers=walls, opening_layers=openings)))
    ok("a file that is not there is refused", code(mcp.tool("drawing_read", path=os.path.join(OUT, "none.dxf"))) is not None)

    print("documents")
    # The example of the guide.
    rows = [["Mark", "Size, mm", "Count"], ["W-1", "1500 x 1400", 4], ["W-2", "1200 x 1400", 2], [{"value": "Total", "colspan": 2, "bold": True}, {"formula": "=SUM(C3:C4)"}]]
    blocks = [{"heading": "Windows"}, {"table": {"columns_mm": [25, 60, 25], "rows": rows}}]
    for name in ("windows.xlsx", "windows.docx"):
        if name.endswith("docx"):
            rows[-1][1] = 6
        made = mcp.tool("document", path=os.path.join(OUT, name), blocks=blocks, replace=True)
        ok(f"{name} is written", "error" not in made and os.path.getsize(os.path.join(OUT, name)) > 1000, made)
    ok("a file that is there is not replaced by itself", code(mcp.tool("document", path=os.path.join(OUT, "windows.docx"), blocks=blocks)) is not None)


def only_reading():
    print("the server that only reads")
    reader = Mcp("--read-only")
    names = [t["name"] for t in reader.ask("tools/list", {})["tools"]]
    ok("it has no tools that change anything", len(names) == 7 and not {"revit_file", "revit_run", "document"} & set(names), names)
    ok("and refuses them by name", code(reader.tool("revit_run", document="a", title="t", mode="apply", commands=[{"name": "edit.undo", "args": {}}])) == "not_allowed")
    ok("it ends when the agent leaves", reader.stop() == 0)


def over_the_network():
    print("the service for an agent on another computer")
    full, read, at = secrets.token_hex(20), secrets.token_hex(20), "127.0.0.1:8349"
    service = subprocess.Popen([EXE, "serve", at], env={**os.environ, "ARCHI_SERVE_KEY": full, "ARCHI_SERVE_READ_KEY": read}, stderr=subprocess.DEVNULL)
    try:
        time.sleep(2)
        far = Mcp("connect", f"http://{at}/mcp", ARCHI_REMOTE_KEY=full)
        ok("the full key gives all tools", len(far.ask("tools/list", {})["tools"]) == 10)
        ok("and they answer", "error" not in far.tool("archi_guide"))
        far.stop()
        reader = Mcp("connect", f"http://{at}/mcp", ARCHI_REMOTE_KEY=read)
        ok("the key for reading gives only what changes nothing", all(t["annotations"]["readOnlyHint"] for t in reader.ask("tools/list", {})["tools"]))
        reader.stop()
    finally:
        service.kill()
        service.wait()


def in_revit(mcp):
    print("a house in Revit")
    status = mcp.tool("revit_status")
    if not ok("Revit answers", "error" not in status, status):
        return
    path = os.path.join(OUT, f"house-{os.getpid()}.rvt")
    made = mcp.tool("revit_file", action="new", path=path)
    if not ok("a new file from the template", "error" not in made, made):
        return
    doc = path
    try:
        house(mcp, doc)
    finally:
        # A file on the screen cannot be closed by a program, so another one is opened in its place.
        other = os.path.join(OUT, f"empty-{os.getpid()}.rvt")
        mcp.tool("revit_file", action="new", path=other)
        closed = mcp.tool("revit_file", action="close", document=doc, discard=True)
        ok("the file is closed without saving", "error" not in closed, closed)


def house(mcp, doc):
    def run(title, *commands, mode="apply"):
        return mcp.tool("revit_run", document=doc, title=title, mode=mode, commands=[{"name": n, "args": a} for n, a in commands])

    seen = mcp.tool("revit_read", document=doc)
    ok("the overview of the file", "error" not in seen and seen.get("levels"), seen)
    level = seen["levels"][0]["name"]

    # The example of the guide, with the level of this template.
    layers = [{"role": "insulation", "material": None, "thickness_mm": 100}, {"role": "bearing", "material": None, "thickness_mm": 200}]
    corners = [[0, 0], [6000, 0], [6000, 4000], [0, 4000]]
    walls = [("wall_type.create", {"id": "WT1", "name": "Exterior 300", "external": True, "layers": layers})]
    for i, (a, b) in enumerate(zip(corners, corners[1:] + corners[:1]), 1):
        walls.append(("wall.create", {"id": f"W{i}", "type": "WT1", "level": level, "start_mm": a, "end_mm": b, "line": "core_outside", "outside": "right", "bottom_mm": 0, "height_mm": 3000}))
    # A different number of openings in every wall tells the sides apart: one to the south, two to the east, three to the north, none to the west.
    openings = [(f"O{w}{n}", w, 700 + 1100 * n) for w, many in ((1, 1), (2, 2), (3, 3)) for n in range(many)]
    walls += [("opening.create", {"id": i, "wall": f"W{w}", "left_mm": x, "width_mm": 600, "bottom_mm": 900, "height_mm": 1200}) for i, w, x in openings]
    trial = run("Walls with openings", *walls, mode="trial")
    ok("a trial builds and keeps nothing", "error" not in trial and trial.get("applied") is False and len(trial["elements"]) == len(walls), trial)
    ok("the model is as it was", mcp.tool("revit_read", document=doc, find={"categories": ["OST_Walls"]}).get("total") == 0)
    done = run("Walls with openings", *walls)
    ok("the same is applied", "error" not in done and done.get("applied") is True, done)
    again = run("Walls with openings", *walls)
    ok("a repeat makes no copies", "error" not in again and all(e.get("already") for e in again["elements"]), again)
    other = run("Another height", ("wall.create", {**walls[1][1], "height_mm": 3300}))
    ok("the same id with other values is refused", code(other) == "exists_different", other)
    ok("and is done by a change", "error" not in (r := run("Higher", *[("wall.change", {"id": f"W{i}", "height_mm": 3200}) for i in range(1, 5)])), r)
    wrong = run("A wrong type", ("wall.create", {**walls[1][1], "id": "W9", "type": "No such type"}))
    ok("a wrong name is refused with its place", code(wrong) == "not_found" and "type" in str(wrong["error"].get("where")), wrong)
    ok("walls are read with their layers", len(mcp.tool("revit_read", document=doc, walls="all").get("walls", [])) == 4)

    floor = mcp.tool("revit_read", document=doc, find={"categories": ["OST_Floors"], "types": True, "limit": 1})
    ok("types are found by category", floor.get("elements"), floor)
    r = run("Floor and room", ("floor.create", {"id": "F1", "type": floor["elements"][0]["name"], "level": level, "top_mm": 0, "contour_mm": corners}),
            ("room.create", {"id": "R1", "level": level, "point_mm": [3000, 2000], "name": "Studio", "number": "1"}))
    ok("a floor and a room", "error" not in r, r)

    print("what the tool can do itself")
    r = run("Own code", ("code.run", {"code": 'var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();\nsay($"walls: {walls.Count}");\n'
                                              "return walls.Where(w => w.Width.Mm() > 250).Select(w => w.Id.Value).ToList();"}), mode="trial")
    ok("the C# of the guide runs", "error" not in r and "walls: 4" in said(r), r)
    r = run("Files", ("code.run", {"code": 'System.IO.File.WriteAllText("x", "y"); return null;'}), mode="trial")
    ok("code that writes files is refused", code(r) == "bad_args", r)
    # A file named by a property, a file named by another word, and what starts a program of its own.
    for why, text in (("a picture", 'new ImageExportOptions { FilePath = "x" }'), ("a point cloud", 'PointCloudType.Create(doc, "rcp", "x")'),
                      ("an analysis of systems", 'new Autodesk.Revit.DB.Analysis.SystemsAnalysisOptions()'), ("another document", 'doc.Application.OpenDocumentFile("x")')):
        r = run("Files", ("code.run", {"code": f"return {text};"}), mode="trial")
        ok(f"code that reaches for {why} is refused", code(r) == "bad_args" and "Not allowed" in said(r), r)
    r = run("Lower", ("wall.change", {"id": "W1", "height_mm": 2500}))
    back = run("Undo", ("edit.undo", {}))
    top = mcp.tool("revit_read", document=doc, walls=["W1"])
    ok("the last action is taken back", "error" not in r and "error" not in back and "3200" in said(top) and "2500" not in said(top), [back, top])
    found = mcp.tool("revit_commands", query="put dimensions on the plan")
    ok("a command is found by words", "job.dimensions" in said(found), found)

    print("views and sheets")
    views = [("plan_view.create", {"id": "V1", "name": "Plan for the check", "level": level, "scale": 100, "cut_mm": 1200, "bottom_mm": 0, "depth_mm": 0, "detail": "medium", "crop_mm": [-2000, -2000, 8000, 6000], "annotation_crop_mm": [10, 10, 10, 10],
                                    # The marks of the template's own sections reach far beyond the crop.
                                    "categories": [{"category": "OST_Sections", "visible": False}, {"category": "OST_Elev", "visible": False}]})]
    for side in ("south", "east", "north", "west"):
        views.append(("facade_view.create", {"id": f"V-{side}", "name": f"From the {side}", "side": side, "box_mm": {"min": [-1000, -1000, -200], "max": [7000, 10000, 3600]}, "scale": 100, "detail": "medium"}))
    r = run("Views", *views)
    ok("a plan and four elevations", "error" not in r, r)
    ok("dimensions of the plan", "error" not in (r := run("Dimensions", ("job.dimensions", {"view": "V1"}))), r)
    ok("tags of the rooms", "error" not in (r := run("Tags", ("tag.all", {"view": "V1", "categories": [{"category": "OST_Rooms"}]}))), r)
    r = run("Schedule", ("schedule.create", {"id": "S1", "name": "Walls for the check", "category": "walls", "fields": [{"field": "OST_Walls"}]}))
    ok("a wrong field of a schedule is refused, not built", "error" in r, r)
    blocks = mcp.tool("revit_read", document=doc, find={"categories": ["OST_TitleBlocks"], "types": True, "limit": 1})
    if blocks.get("elements"):
        r = run("Sheet", ("job.sheet", {"number": "A-901", "name": "Check", "title_block": blocks["elements"][0]["uid"], "contents": [{"view": "Plan for the check"}, {"view": "From the west"}]}))
        if ok("a sheet from one description", "error" not in r, r):
            pdf = os.path.join(OUT, f"sheet-{os.getpid()}.pdf")
            r = run("PDF", ("export.pdf", {"sheets": [{"sheet": "A-901"}], "path": pdf}))
            ok("and its PDF", "error" not in r and os.path.isfile(pdf), r)
            ok("a picture of the sheet", keep("sheet.png", mcp.tool("revit_view", document=doc, view="A-901")))
    else:
        print("  -    this template has no title block: no sheet")
    ok("a picture of the plan", keep("plan.png", mcp.tool("revit_view", document=doc, view="Plan for the check")))
    for side in ("south", "east", "north", "west"):
        ok(f"a picture from the {side}", keep(f"{side}.png", mcp.tool("revit_view", document=doc, view=f"From the {side}")) and keep(f"{side}-3d.png", mcp.tool("revit_view", document=doc, **{"from": side})))
    # Which wall a view looks at is told by its direction: it points from the model to the viewer.
    r = run("Directions", ("code.run", {"code": 'return new FilteredElementCollector(doc).OfClass(typeof(ViewSection)).Cast<ViewSection>().Where(v => v.Name.StartsWith("From the ")).ToDictionary(v => v.Name, v => $"{Math.Round(v.ViewDirection.X)} {Math.Round(v.ViewDirection.Y)}");'}), mode="trial")
    told = said(r).replace("-0", "0")
    ok("each elevation looks from its own side", all(f'"From the {s}": "{d}"' in told for s, d in (("south", "0 -1"), ("east", "1 0"), ("north", "0 1"), ("west", "-1 0"))), r)

    mended(mcp, doc, run, level)
    told_by_a_project(mcp, doc, run, level)
    print("terrain")
    land = [[-5000, -5000, 0], [11000, -5000, 0], [11000, 9000, 500], [-5000, 9000, 500]]
    r = run("Terrain", ("terrain.create", {"id": "T1", "level": level, "points": [{"at_mm": p} for p in land]}))
    if ok("terrain", "error" not in r, r):
        number = mcp.tool("revit_read", document=doc, find={"kinds": ["terrain"], "return": {"geometry": True}})
        ident = str(number["elements"][0].get("element_id") or number["elements"][0].get("id"))
        r = run("Pit", ("floor.create", {"id": "F2", "type": floor["elements"][0]["name"], "level": level, "top_mm": 0, "contour_mm": [[1000, 1000], [5000, 1000], [5000, 3000], [1000, 3000]]}),
                ("terrain.excavate", {"terrain": ident, "elements": [{"element": "F2"}]}), mode="trial")
        ok("terrain is found by its number in Revit", code(r) != "not_found", [ident, r])
        thick = [("floor_type.create", {"id": "FT3", "name": "Block 5000", "layers": [{"role": "bearing", "material": None, "thickness_mm": 5000}]}),
                 ("floor.create", {"id": "F3", "type": "FT3", "level": level, "top_mm": number["elements"][0]["geometry"]["bbox_mm"]["min"][2] - 500 + 5000 - seen["levels"][0]["elevation_mm"], "contour_mm": [[1000, 1000], [5000, 1000], [5000, 3000], [1000, 3000]]})]
        r = run("A deep pit", *thick, ("terrain.excavate", {"terrain": "T1", "elements": [{"element": "F3"}]}), mode="trial")
        ok("a pit through the whole terrain is told", "error" not in r and "right through" in said(r), r)
    print("checks")
    for name, args in (("check.model", {}), ("check.sheets", {}), ("job.volumes", {})):
        ok(name, "error" not in (r := run(name, (name, args), mode="trial")), r)


def told_by_a_project(mcp, doc, run, level):
    """What went wrong while a real project was drawn: every one of these was refused or came out wrong."""
    print("what a real project has shown")
    fields = lambda r, id: {m["field"]: m["got"] for e in r.get("elements", []) if e.get("id") == id for m in e.get("measured", [])}
    block = lambda kind, id, mm: (kind + ".create", {"id": id, "name": f"{kind} {mm}", "layers": [{"role": "bearing", "material": None, "thickness_mm": mm}]})
    wall = lambda id, a, b, **more: ("wall.create", {"id": id, "type": "WT600", "level": level, "line": "outside", "outside": "right", "bottom_mm": 0, "height_mm": 3000, "start_mm": a, "end_mm": b, **more})
    ok("types for the checks", "error" not in (r := run("Types", block("wall_type", "WT600", 600), block("floor_type", "FT200", 200))), r)

    # The rise of this arc is rounded to a whole millimetre, so it is not quite smooth where the straight walls begin.
    corner = [wall("RC1", [20000, 0], [25000, 0]), wall("RC2", [25000, 0], [26500, 1500], bulge_mm=-439), wall("RC3", [26500, 1500], [26500, 5500])]
    r = run("A rounded corner", *corner)
    ok("a rounded corner of rounded numbers is built, and what Revit moved is told", "error" not in r and "almost smoothly" in said(r), r)
    ok("a repeat finds it", "error" not in (r := run("A rounded corner", *corner)) and all(e.get("already") for e in r["elements"]), r)

    mistakes = [wall("E1", [20000, 20000], [25000, 20000]), wall("E2", [20000, 22000], [25000, 22000], type="No such type"),
                ("opening.create", {"id": "EO", "wall": "E2", "left_mm": 500, "width_mm": 900, "bottom_mm": 900, "height_mm": 1200}),
                ("opening.create", {"id": "EP", "wall": "E1", "left_mm": 4800, "width_mm": 900, "bottom_mm": 900, "height_mm": 1200})]
    r = run("Two mistakes", *mistakes)
    told = [r.get("error", {})] + r.get("error", {}).get("also_refused", [])
    ok("all mistakes of a batch are told at once, without those that only follow", [e.get("where") for e in told] == ["commands[1].args.type", "commands[3].args.width_mm"], r)
    r = run("Two wrong fields", ("wall.create", {"id": "E3", "typ": "x"}), ("wal.create", {}))
    ok("and those of its fields too", [e["code"] for e in r["error"].get("also_refused", [])] == ["not_found"], r)
    ok("nothing of such a batch is left", "E1" not in said(mcp.tool("revit_read", document=doc, find={"categories": ["OST_Walls"], "limit": 500})))

    own = ("family.create", {"name": "Own window", "category": "Windows", "placing": "in_wall", "params": [{"name": "Width", "data": "length", "value": 900}, {"name": "Height", "data": "length", "value": 1200}],
                             "bodies": [{"name": "Frame", "shape": "box", "x": ["-Width/2", "Width/2"], "y": [-30, 30], "z": [0, "Height"]}]})
    ok("a category is understood in English in a Revit of any language", "error" not in (r := run("A window", own)), r)
    turned = [(side, hand, face) for side in ("left", "right") for hand in ("left", "right") for face in ("outside", "inside")]
    stuck = [t for i, t in enumerate(turned) if "error" in run("Turned", wall("TW", [20000, 9000], [25000, 9000], outside=t[0]), ("window.create", {
        "id": "TO", "wall": "TW", "type": "Own window", "left_mm": 1000, "bottom_mm": 900, "opens_to": t[1], "faces": t[2]}), mode="trial")]
    ok("an own window turns every way in a wall of either direction", not stuck, stuck)

    belt = [wall("BW", [20000, 12000], [25000, 12000], line="center"), ("window.create", {"id": "BO", "wall": "BW", "type": "Own window", "left_mm": 1000, "bottom_mm": 900}),
            ("floor.create", {"id": "BB", "type": "FT200", "level": level, "top_mm": 2300, "contour_mm": [[20000, 11700], [25000, 11700], [25000, 12300], [20000, 12300]]}),
            ("element.join", {"elements": [{"element": "BB"}], "with": [{"element": "BW"}], "cuts": "elements"})]
    r = run("A belt over a window", *belt)
    ok("a window keeps its place right under a concrete belt", "error" not in r, r)
    r = run("Moved under the belt", ("window.change", {"id": "BO", "left_mm": 1500}))
    ok("and may be moved there", "error" not in r and fields(r, "BO").get("left_mm") == 1500, r)

    levels = sorted(l["elevation_mm"] for l in mcp.tool("revit_read", document=doc)["levels"])
    above = [z - levels[0] for z in levels if z - levels[0] >= 1800]
    r = run("The height of the room", ("room.change", {"id": "R1", "height_mm": 2600}))
    was = [c.get("was") for e in r.get("elements", []) for c in e.get("changes", []) if c["field"] == "height_mm"]
    ok("a room goes up to the next storey by itself, and otherwise when told", "error" not in r and fields(r, "R1").get("height_mm") == 2600 and (not above or was == [above[0]]), [r, above])

    red = "#B0452C"
    r = run("A material", ("material.create", {"id": "MR", "name": "Clay red", "color": red}))

    def looks():
        """The colors of the appearances of this name. They come in parts: a file has a hundred of them."""
        found, total = [], 1
        while len(found) < total:
            part = mcp.tool("revit_read", document=doc, offset=len(found), find={"kinds": ["appearance"], "limit": 1000, "return": {"values": True}})
            if not part.get("elements"):
                break
            found, total = found + part["elements"], part["total"]
        return [e["values"].get("color") for e in found if e["name"] == "Clay red"]

    ok("a material with nothing but a color has it on realistic pictures too", "error" not in r and looks() == [red], [r, looks()])
    r = run("Another color", ("material.change", {"id": "MR", "color": "#2C45B0"}))
    ok("and its look follows the color", "error" not in r and looks() == ["#2C45B0"], [r, looks()])
    r = run("A tint", ("appearance.create", {"id": "AT", "name": "Tinted", "color": "#FFFFFF", "tint": red}))
    ok("an appearance takes a tint", "error" not in r and fields(r, "AT").get("tint") == red, r)

    r = run("Deep ground", ("terrain_type.create", {"id": "TT", "name": "Deep ground", "layers": [{"role": "finish", "material": None, "thickness_mm": 200}, {"role": "bearing", "material": None, "thickness_mm": 3800}]}),
            ("terrain.create", {"id": "TD", "type": "Deep ground", "level": level, "points": [{"at_mm": p} for p in ([30000, 0, 0], [40000, 0, 0], [40000, 9000, 0], [30000, 9000, 0])]}),
            block("floor_type", "FT1500", 1500), ("floor.create", {"id": "PF", "type": "FT1500", "level": level, "top_mm": -1000 - levels[0], "contour_mm": [[32000, 2000], [36000, 2000], [36000, 6000], [32000, 6000]]}),
            ("terrain.excavate", {"terrain": "TD", "elements": [{"element": "PF"}]}), mode="trial")
    ok("the ground may be made as deep as a pit needs", "error" not in r and "right through" not in said(r), r)


# A table of two materials, in metres, y up: a top on one block.
TABLE = """
usemtl Oak
v -0.6 0.70 -0.3\nv 0.6 0.70 -0.3\nv 0.6 0.70 0.3\nv -0.6 0.70 0.3\nv -0.6 0.75 -0.3\nv 0.6 0.75 -0.3\nv 0.6 0.75 0.3\nv -0.6 0.75 0.3
f 1 2 3 4\nf 8 7 6 5\nf 1 5 6 2\nf 2 6 7 3\nf 3 7 8 4\nf 4 8 5 1
usemtl Steel
v -0.1 0 -0.1\nv 0.1 0 -0.1\nv 0.1 0 0.1\nv -0.1 0 0.1\nv -0.1 0.70 -0.1\nv 0.1 0.70 -0.1\nv 0.1 0.70 0.1\nv -0.1 0.70 0.1
f -8/1/1 -7/1/1 -6/1/1 -5/1/1\nf -1 -2 -3 -4\nf -8 -4 -3 -7\nf -7 -3 -2 -6\nf -6 -2 -1 -5\nf -5 -1 -4 -8
"""


def mended(mcp, doc, run, level):
    """What people have stumbled over once."""
    print("feet, joints, layers, tags")
    base = {"type": "WT1", "level": level, "line": "core_outside", "outside": "right", "bottom_mm": 0, "height_mm": 3000}
    r = run("Feet and inches", ("wall.create", {**base, "id": "WF", "start_mm": ["70'", "0'"], "end_mm": ["80' 6\"", "0'"], "height_mm": "9' 1/2\""}))
    wall = said(mcp.tool("revit_read", document=doc, walls=["WF"]))
    ok("lengths in feet and inches", "error" not in r and "21336" in wall and "24536.4" in wall and "2755.9" in wall, [r, wall])
    corner = [("wall.create", {**base, "id": "WJ1", "start_mm": [20000, 5000], "end_mm": [24000, 5000]}), ("wall.create", {**base, "id": "WJ2", "start_mm": [24000, 5000], "end_mm": [24000, 9000]})]
    ok("two walls in a corner", "error" not in (r := run("A corner", *corner)), r)
    for to in (25500, 23000, 24000, 22000):
        r = run("The end goes away from its neighbour", ("wall.change", {"id": "WJ1", "end_mm": [to, 5000]}))
        ok(f"a joined end of a wall goes where it is told: {to}", "error" not in r and str(to) in said(mcp.tool("revit_read", document=doc, walls=["WJ1"])), r)
    r = run("Tiles", ("wall_type.create", {"id": "WT2", "name": "Tiles 20", "layers": [{"role": "finish", "material": None, "thickness_mm": 12}, {"role": "finish", "material": None, "thickness_mm": 8}]}))
    ok("a type of finish alone", "error" not in r, r)
    r = run("No thickness", ("wall_type.create", {"id": "WT3", "name": "Nothing", "layers": [{"role": "finish", "material": None, "thickness_mm": 0}, {"role": "bearing", "material": None, "thickness_mm": 100}]}))
    ok("a layer without thickness is refused with a reason", code(r) == "bad_args" and "membrane" in said(r), r)
    r = run("Joints by lists", ("element.join", {"elements": [{"element": "F1"}], "with": [{"element": f"W{i}"} for i in range(1, 5)] + [{"element": "WF"}]}))
    ok("what touches is joined, what does not is named", "error" not in r and "skipped" in said(r) and "do not touch" in said(r), r)
    ok("a list that touches nothing is refused", "error" in (r := run("Nothing to join", ("element.join", {"elements": [{"element": "F1"}], "with": [{"element": "WF"}]}))), r)
    rooms = mcp.tool("revit_read", document=doc, find={"categories": ["OST_Rooms"]})
    ok("a room is found with its number", rooms["elements"][0].get("number") == "1", rooms)
    # The second time is the one that failed: Revit kept a plan that was no more.
    ways = [run("Ways out", ("check.path", {"exit_points": [{"level": level, "point_mm": [500, 500]}]}), mode="trial") for _ in range(2)]
    # From the corner 500 mm off both faces to the exit: 5000 along one wall, 3000 along the other.
    ok("ways out are found, and found again", all("error" not in w and w["elements"][0]["result"]["rooms"][0]["length_mm"] == 5831 for w in ways), ways)
    r = run("A plan of a part", ("plan_view.create", {"id": "V2", "name": "A part", "level": level, "scale": 100, "cut_mm": 1200, "bottom_mm": 0, "depth_mm": 0, "detail": "medium", "crop_mm": [-1000, -1000, 2600, 5000]}), ("tag.all", {"view": "V2", "categories": [{"category": "OST_Rooms"}]}))
    where = run("Where is the tag", ("code.run", {"code": 'var v = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().First(x => x.Name == "A part");\n'
                                                  'return new FilteredElementCollector(doc, v.Id).OfCategory(BuiltInCategory.OST_RoomTags).Select(t => t.get_BoundingBox(v)).Select(b => $"edge {Math.Round(b.Max.X.Mm())}").ToList();'}), mode="trial")
    edges = [int(w.split('"')[0]) for w in said(where).split('"edge ')[1:]]
    ok("the tag of a room stays inside the crop", "error" not in r and (not edges or max(edges) <= 2601), [r, where])

    print("a family out of a 3D model")
    path = os.path.join(OUT, "table.obj")
    with open(path, "w") as f:
        f.write(TABLE)
    table = {"name": "Table from a file", "path": path, "unit": "m", "category": "OST_Furniture", "materials": [{"in_file": "Oak", "material": "Oak, oiled"}]}
    r = run("A table", ("family.from_model", table), ("component.create", {"id": "TB1", "type": "Table from a file", "level": level, "point_mm": [3000, 2000], "angle_deg": 90}))
    ok("a table from a file stands in the room", "error" not in r and "Oak, oiled" in said(r), r)
    size = mcp.tool("revit_read", document=doc, find={"categories": ["OST_Furniture"], "return": {"geometry": True}})
    box = size["elements"][0]["geometry"]["bbox_mm"] if size.get("elements") else {"min": [0] * 3, "max": [0] * 3}
    ok("and is of the size of the file, turned as asked", all(abs(b - a - is_) < 0.1 for a, b, is_ in zip(box["min"], box["max"], (600, 1200, 750))), size)
    ok("a repeat brings nothing new", "already" in said(r := run("A table", ("family.from_model", table))) and "error" not in r, r)
    ok("a wrong unit is noticed", code(r := run("Too big", ("family.from_model", {**table, "name": "Big", "unit": "mm"}))) == "bad_args" and "unit" in said(r), r)
    ok("a picture of the room", keep("room.png", mcp.tool("revit_view", document=doc, view="Plan for the check")))


if __name__ == "__main__":
    shutil.rmtree(OUT, ignore_errors=True)
    os.makedirs(OUT, exist_ok=True)  # the file that is open in Revit since the last run stays
    server = Mcp()
    without_revit(server)
    only_reading()
    over_the_network()
    if "--revit" in sys.argv:
        in_revit(server)
    ok("the server ends when the agent leaves", server.stop() == 0)
    print(f"\n{count - len(failed)} of {count} passed" + (f"; failed: {'; '.join(failed)}" if failed else ""))
    sys.exit(1 if failed else 0)
