"""Writes the sample drawings as plain ASCII DXF, without any DXF library.

The truth files next to the drawings are derived by hand and are not produced here.
Run: python make.py
"""

import math
from pathlib import Path

HERE = Path(__file__).parent


def pairs(*items):
    return "".join(f"{code}\n{value}\n" for code, value in zip(items[::2], items[1::2]))


def num(v):
    return f"{v:.9f}".rstrip("0").rstrip(".")


def line(layer, a, b):
    return pairs(0, "LINE", 8, layer, 10, num(a[0]), 20, num(a[1]), 11, num(b[0]), 21, num(b[1]))


def poly(layer, points, closed=False):
    out = pairs(0, "LWPOLYLINE", 8, layer, 90, len(points), 70, int(closed))
    return out + "".join(pairs(10, num(x), 20, num(y)) for x, y in points)


def old_poly(layer, points, closed=False):
    out = pairs(0, "POLYLINE", 8, layer, 66, 1, 70, int(closed))
    out += "".join(pairs(0, "VERTEX", 8, layer, 10, num(x), 20, num(y)) for x, y in points)
    return out + pairs(0, "SEQEND", 8, layer)


def text(layer, at, value):
    return pairs(0, "TEXT", 8, layer, 10, num(at[0]), 20, num(at[1]), 40, 100, 1, value)


def mtext(layer, at, value):
    return pairs(0, "MTEXT", 8, layer, 10, num(at[0]), 20, num(at[1]), 40, 100, 1, value)


def arc(layer, centre, radius, start, end):
    return pairs(0, "ARC", 8, layer, 10, num(centre[0]), 20, num(centre[1]), 40, num(radius), 50, start, 51, end)


def circle(layer, centre, radius):
    return pairs(0, "CIRCLE", 8, layer, 10, num(centre[0]), 20, num(centre[1]), 40, num(radius))


def insert(layer, name, at, sx=1, sy=1, turn=0, values=()):
    """`values` are attributes: a tag, its text and whether it is hidden."""
    out = pairs(0, "INSERT", 8, layer, 66, int(bool(values)), 2, name, 10, num(at[0]), 20, num(at[1]), 41, sx, 42, sy, 50, turn)
    for tag, value, hidden in values:
        out += pairs(0, "ATTRIB", 8, layer, 10, num(at[0]), 20, num(at[1]), 40, 100, 1, value, 2, tag, 70, int(hidden))
    return out + (pairs(0, "SEQEND", 8, layer) if values else "")


def dimension(layer, a, b, at, turn=None, words="", block=None):
    """Along its own two points, or along the direction `turn`; its line goes through `at`; `block` holds what is drawn."""
    out = pairs(0, "DIMENSION", 8, layer) + (pairs(2, block) if block else "") + pairs(10, num(at[0]), 20, num(at[1]))
    out += pairs(11, num(at[0]), 21, num(at[1]), 70, 1 if turn is None else 0, 1, words)
    return out + pairs(13, num(a[0]), 23, num(a[1]), 14, num(b[0]), 24, num(b[1]), 50, turn or 0)


def block(name, *entities):
    return pairs(0, "BLOCK", 8, "0", 2, name, 70, 0, 10, 0, 20, 0) + "".join(entities) + pairs(0, "ENDBLK", 8, "0")


def box(layer, a, b):
    return poly(layer, [a, (b[0], a[1]), b, (a[0], b[1])], closed=True)


def hatch(layer, a, b, pattern, hole=None):
    """A rectangle hatched at 45 degrees, with a rectangular hole."""
    boxes = [(a, b)] + ([hole] if hole else [])
    out = pairs(0, "HATCH", 8, layer, 10, 0, 20, 0, 30, 0, 210, 0, 220, 0, 230, 1, 2, pattern, 70, 0, 71, 0, 91, len(boxes))
    for a, b in boxes:
        out += pairs(92, 2, 72, 0, 73, 1, 93, 4)
        out += "".join(pairs(10, num(x), 20, num(y)) for x, y in (a, (b[0], a[1]), b, (a[0], b[1]))) + pairs(97, 0)
    return out + pairs(75, 0, 76, 1, 52, 0, 41, 1, 77, 0, 78, 1, 53, 45, 43, 0, 44, 0, 45, -50, 46, 50, 79, 0, 98, 0)


def window(centre, size, seen, view, turn=0, flags=0, frozen=()):
    """A window of a sheet: `seen` is the height of what it shows, `view` the middle of that in its own axes."""
    out = pairs(0, "VIEWPORT", 67, 1, 8, "0", 10, num(centre[0]), 20, num(centre[1]), 40, size[0], 41, size[1], 68, 2, 69, 2)
    out += pairs(12, num(view[0]), 22, num(view[1]), 16, 0, 26, 0, 36, 1, 17, 0, 27, 0, 37, 0, 45, seen, 51, turn, 90, flags)
    return out + "".join(pairs(331, handle) for handle in frozen)


def layout(name, block, order, printing=()):
    return pairs(0, "LAYOUT", 100, "AcDbPlotSettings", *printing, 100, "AcDbLayout", 1, name, 71, order, 330, block)


def section(name, body):
    return pairs(0, "SECTION", 2, name) + body + pairs(0, "ENDSEC")


def write(name, entities, blocks=(), units=4, version="AC1027", encoding="utf-8", tables="", objects=""):
    header = pairs(9, "$ACADVER", 1, version)
    if encoding == "cp1251":
        header += pairs(9, "$DWGCODEPAGE", 3, "ANSI_1251")
    if units is not None:
        header += pairs(9, "$INSUNITS", 70, units)
    dxf = section("HEADER", header)
    if tables:
        dxf += section("TABLES", tables)
    if blocks:
        dxf += section("BLOCKS", "".join(blocks))
    dxf += section("ENTITIES", "".join(entities))
    if objects:
        dxf += section("OBJECTS", objects)
    dxf += pairs(0, "EOF")
    (HERE / name).write_bytes(dxf.replace("\n", "\r\n").encode(encoding))


def wall(move=lambda p: p, scale=1.0):
    """The bearing layer of testbed/examples/wall.json: faces on y=0 and y=-200, opening x 2000..3500."""

    def m(x, y):
        return move((x * scale, y * scale))

    out = []
    for y in (0, -200):
        out.append(line("Walls", m(0, y), m(2000, y)))
        out.append(line("Walls", m(3500, y), m(6000, y)))
    for x in (0, 2000, 3500, 6000):
        out.append(line("Walls", m(x, 0), m(x, -200)))
    for y in (-80, -120):
        out.append(line("Windows", m(2000, y), m(3500, y)))
    out.append(text("Windows", m(2500, 250), "W-1"))
    out.append(line("Dimensions", m(0, 600), m(6000, 600)))
    out.append(pairs(0, "DIMENSION", 8, "Dimensions", 10, num(m(6000, 600)[0]), 20, num(m(6000, 600)[1]), 70, 32, 1, "6000"))
    return out


def turned(p):
    """30 degrees anticlockwise, then far from the origin."""
    c, s = math.cos(math.radians(30)), math.sin(math.radians(30))
    return (p[0] * c - p[1] * s + 1_000_000, p[0] * s + p[1] * c + 2_000_000)


def plan():
    """8000 x 5000 outside, outer walls 300, partition 120 at x 5000..5120; two windows, two doors."""
    walls = "Walls"
    out = [
        poly(walls, [(0, 2900), (0, 5000), (6000, 5000), (6000, 4700), (300, 4700), (300, 2900)], closed=True),
        poly(walls, [(7000, 5000), (8000, 5000), (8000, 0), (3000, 0), (3000, 300), (5000, 300)]),
        old_poly(walls, [(5120, 300), (7700, 300), (7700, 4700), (7000, 4700), (7000, 5000)]),
        poly(walls, [(1500, 0), (0, 0), (0, 2000), (300, 2000), (300, 300), (1500, 300)], closed=True),
        # The partition is a block laid along its own X axis and turned by 90 degrees,
        # with its upper part in a nested block that is stretched twice along X.
        insert(walls, "Partition", (5120, 300), turn=90),
        # Windows: lines in the bottom one, a named block in the top one.
        line("Windows", (1500, 100), (3000, 100)),
        line("Windows", (1500, 200), (3000, 200)),
        text("Windows", (2100, -300), "W-1"),
        insert("Openings", "Window_1000", (6000, 4850)),
        # Doors: a leaf with its swing on the left, only a mark in the partition.
        line("Doors", (300, 2000), (1200, 2000)),
        arc("Doors", (300, 2000), 900, 0, 90),
        text("Door marks", (5300, 1450), "D-2"),
        # Clutter.
        line("Furniture", (600, 600), (2600, 600)),
        line("Furniture", (600, 800), (2600, 800)),
        insert("Furniture", "Table", (3500, 2500)),
        line("Hatching", (0, 3000), (300, 3300)),
        line("Hatching", (0, 3200), (300, 3500)),
        line("Dimensions", (0, 5500), (8000, 5500)),
        text("Rooms", (2500, 2500), "Room 1"),
    ]
    blocks = [
        block(
            "Partition",
            line("0", (0, 0), (700, 0)),
            line("0", (0, 120), (700, 120)),
            line("0", (700, 0), (700, 120)),
            insert("0", "Piece", (1600, 0), sx=2),
        ),
        block(
            "Piece",
            line("0", (0, 0), (1400, 0)),
            line("0", (0, 120), (1400, 120)),
            line("0", (0, 0), (0, 120)),
        ),
        block("Window_1000", line("0", (0, -30), (1000, -30)), line("0", (0, 30), (1000, 30))),
        block("Table", poly("0", [(0, 0), (800, 0), (800, 600), (0, 600)], closed=True)),
    ]
    return out, blocks


def piers():
    """A 300 wall with two windows and a pier between them that is shorter than the wall is thick."""
    out = []
    for x0, x1 in ((0, 1000), (2000, 2200), (3200, 4000)):
        out.append(poly("Walls", [(x0, 0), (x1, 0), (x1, 300), (x0, 300)], closed=True))
    return out


def triangle():
    """Equilateral room, outer side 6000, walls 200: a corner angle that is not square."""
    h = 3000 * math.sqrt(3)
    k = 200 * math.sqrt(3)
    outer = [(0, 0), (6000, 0), (3000, h)]
    inner = [(k, 200), (6000 - k, 200), (3000, h - 400)]
    return [poly("Walls", outer, closed=True), poly("Walls", inner, closed=True)]


def house():
    """An L-shaped house with walls 300: 10000 along the street and 9000 deep, its short part 4000 deep. The wall between
    the parts runs on inside as a partition; a partition 120 stands at x 6000..6120. A fence 200 stands apart."""
    return [
        poly("Walls", [(0, 0), (10000, 0), (10000, 4000), (4000, 4000), (4000, 9000), (0, 9000)], closed=True),
        poly("Walls", [(300, 300), (9700, 300), (9700, 3700), (3700, 3700), (3700, 8700), (300, 8700)], closed=True),
        box("Walls", (300, 3700), (3700, 4000)),
        box("Walls", (6000, 300), (6120, 3700)),
        box("Walls", (12000, 0), (12200, 5000)),
    ]


def wings():
    """Two walls on one straight line with a courtyard between them, each turning a corner there."""
    return [
        poly("Walls", [(0, 0), (2000, 0), (2000, -3000), (1800, -3000), (1800, -200), (0, -200)], closed=True),
        poly("Walls", [(4000, 0), (6000, 0), (6000, -200), (4200, -200), (4200, -3000), (4000, -3000)], closed=True),
    ]


def body(layer, a, b, pattern):
    """A hatched rectangle with its sides."""
    return [box(layer, a, b), hatch(layer, a, b, pattern)]


def hatched():
    """A concrete wall 200 with insulation 100 on the street side and a window, a concrete wall 120 inside.
    On the layer of the walls there are also, without a hatch: the frame of the window, a stair with its railing, a porch
    and a frame under a door that stands apart. Over the solid part of the outer wall two lines of a window are drawn."""
    out = []
    for a, b in ((0, 2000), (3500, 6000)):
        out += body("Walls", (a, 0), (b, -200), "ANSI33") + body("Insulation", (a, -200), (b, -300), "ANSI37")
    out += body("Walls", (4000, 0), (4120, 3000), "ANSI33")
    out.append(box("Walls", (2000, -190), (3500, -70)))
    out += [line("Walls", (1000, y), (2200, y)) for y in range(1000, 2501, 300)]
    out += [line("Walls", (x, 1000), (x, 2500)) for x in (1550, 1650)]
    out.append(box("Walls", (0, -1500), (1500, -1700)))
    out.append(box("Walls", (8000, -1000), (8900, -1060)))
    out += [line("Doors", (8000, y), (8900, y)) for y in (-1020, -1040)]
    out += [line("Windows", (4500, y), (5500, y)) for y in (-120, -160)]
    return out


def joints():
    """Hatched bodies whose lines meet where no wall ends. Two concrete walls 200 at a corner with insulation 100
    around it; a wall 300 with two windows and a cross wall 200 beside the pier between them; a wall 400 of four
    bodies with a door and two pilasters on its side; a wall of four equal layers 100."""
    out = [
        poly("Insulation", [(-100, 5000), (-100, -100), (6000, -100)]),
        poly("Walls", [(0, 5000), (0, 0), (6000, 0)]),
        poly("Walls", [(200, 5000), (200, 200), (6000, 200)]),
        line("Walls", (-100, 5000), (200, 5000)),
        line("Walls", (6000, -100), (6000, 200)),
        hatch("Insulation", (-100, -100), (6000, 0), "ANSI37"),
        hatch("Insulation", (-100, 0), (0, 5000), "ANSI37"),
        hatch("Walls", (0, 0), (6000, 200), "ANSI33"),
        hatch("Walls", (0, 200), (200, 5000), "ANSI33"),
    ]
    for a, b in ((10000, 11000), (12000, 12400), (13600, 15000)):
        out += body("Walls", (a, 0), (b, -300), "ANSI33")
    out += body("Walls", (12400, 0), (12600, -3000), "ANSI33")
    for a, b in ((0, 600), (600, 800), (800, 1000), (1900, 6000)):
        out += body("Walls", (20000, a), (20400, b), "ANSI33")
    out += body("Walls", (20400, 2700), (20650, 3000), "ANSI33") + body("Walls", (20400, 4500), (20900, 4800), "ANSI33")
    for i, pattern in enumerate(("ANSI31", "ANSI37", "ANSI31", "ANSI37")):
        out += body("Walls", (30000, i * 100), (33000, i * 100 + 100), pattern)
    return out


def breaks():
    """Four walls 200: with a wide window, with the same break empty, with a window drawn over it without a break.
    Along a face of the last one runs a line of the windows' layer; six short lines stand apart."""
    out = []
    for y in (0, 3000):
        out += [box("Walls", (0, y), (2000, y - 200)), box("Walls", (6000, y), (8000, y - 200))]
    out.append(box("Walls", (0, 6000), (8000, 5800)))
    out += [line("Windows", (2000, y), (6000, y)) for y in (-80, -120)]
    out += [line("Windows", (3000, y), (4500, y)) for y in (5920, 5880)]
    out += [line("Windows", (x, 6000), (x, 5800)) for x in (3000, 4500)]
    out.append(line("Windows", (5500, 6000), (7000, 6000)))
    out += [line("Walls", (x, 0), (x, 300)) for x in range(10000, 15001, 1000)]
    return out


def sheets():
    """A plan and a facade 50 m apart. The first sheet, A3, shows the plan 1:50 without the furniture, the facade
    turned by a quarter 1:100, and has a window that is off; the second one is only drawn on.
    The cupboard is a block on the layer of the furniture, its lines are on the layer of the walls."""
    furniture = lambda x: [line("Furniture", (x + 1000, y), (x + 2000, y)) for y in range(500, 2300, 200)]
    model = [box("Walls", (0, 0), (6000, 3000)), box("Walls", (200, 200), (5800, 2800)), *furniture(0)]
    model.append(insert("Furniture", "Cabinet", (4000, 1000)))
    model += [box("Facade", (50000, 0), (56000, 3000)), *furniture(50000)]
    for at, title in (((2000, 3500), "Level 1 plan"), ((52000, 3500), "Elevation 1-2")):
        model.append(pairs(0, "TEXT", 8, "Labels", 10, num(at[0]), 20, num(at[1]), 40, 300, 1, title))
    first = [
        window((150, 150), (200, 148), 1, (0, 0)).replace(pairs(69, 2), pairs(69, 1)),
        window((110, 150), (160, 100), 5000, (3000, 1500), frozen=("2B",)),
        window((300, 150), (100, 80), 8000, (-1500, 53000), turn=90),
        window((300, 50), (50, 50), 8000, (3000, 1500), flags=0x20000),
        pairs(0, "TEXT", 67, 1, 8, "Labels", 10, 300, 20, 20, 40, 5, 1, "Sheet 1"),
    ]
    blocks = [block("*Paper_Space0", line("Labels", (0, 0), (100, 100))), block("Cabinet", box("Walls", (0, 0), (600, 600)))]
    record = lambda kind, handle, name: pairs(0, kind, 5, handle, 2, name, 70, 0, 62, 7)
    layers = [record("LAYER", handle, name) for handle, name in (("2A", "Walls"), ("2B", "Furniture"), ("2C", "Facade"), ("2D", "Labels"))]
    spaces = [record("BLOCK_RECORD", handle, name) for handle, name in (("1A", "*Paper_Space"), ("1B", "*Paper_Space0"))]
    paper = (40, 5, 41, 5, 42, 5, 43, 5, 44, 297, 45, 420, 46, 0, 47, 0, 142, 1, 143, 1, 72, 1, 73, 1, 74, 5)
    objects = layout("A-2", "1B", 2) + layout("A-1", "1A", 1, paper)
    return model + first, blocks, "".join(layers + spaces), objects


def objects():
    """What is not a wall. Axes 1, 2 and A, the last one in two pieces between two circles, and axis 2 of another plan on
    the same line. No axes, though in circles too: a pointer to a detail, the number of a room, a number over a line, one
    beside its line, one that is small in its circle, one with its line on a layer that is off. Columns: a square, a round one, one with a round side. A pump, a block with
    its data, mirrored and turned; a door and an oval inside other blocks; a floor with a hole. Three dimensions: with
    the number in their block, with a wrong number, without any. A dynamic block and the same one made longer, which
    is kept as a block without a name. One more wrong dimension is on the layer that is off."""
    bubble = lambda at, name: circle("Axes", at, 400) + text("Axes", (at[0] - 50, at[1] - 100), name).replace(pairs(40, 100), pairs(40, 250))
    out = [bubble((0, -2000), "1"), line("Axes", (0, -1600), (0, 6500)), bubble((6000, -2000), "2"), line("Axes", (6000, 6500), (6000, -1600))]
    out += [bubble((-2000, 0), "A"), line("Axes", (-1600, 0), (3000, 0)), line("Axes", (3200, 0), (7600, 0)), bubble((8000, 0), "A")]
    out += [bubble((10000, 5000), "5"), text("Axes", (9950, 5100), "2"), line("Axes", (9720, 4720), (9000, 4000)), bubble((3000, 5000), "7")]
    out += [bubble((6000, 9000), "2"), line("Axes", (6000, 9400), (6000, 16000)), bubble((12000, 5000), "6"), line("Axes", (11600, 5000), (12400, 5000))]
    out += [bubble((14000, 5000), "8"), line("Axes", (14282.843, 5282.843), (16000, 5282.843)), bubble((24000, 5000), "9"), line("Hidden", (24000, 4600), (24000, 500))]
    out += [circle("Axes", (18000, 5000), 1200), text("Axes", (17950, 4950), "3"), line("Axes", (18000, 3800), (18000, 500))]
    out += [box("Columns", (-200, -200), (200, 200)), circle("Columns", (6000, 0), 250)]
    rounded = [(3000, -200), (3400, -200), (3400, 200), (3000, 200)]
    out.append(poly("Columns", rounded, closed=True).replace(pairs(20, -200, 10, 3400, 20, 200), pairs(20, -200, 42, 1, 10, 3400, 20, 200)))
    data = (("MARK", "P-1", False), ("POWER", "5.5 kW", False), ("CODE", "77", True))
    out.append(insert("Equipment", "Pump", (2000, 3000), sx=-1, turn=90, values=data))
    out += [insert("0", "Plan", (20000, 0), sy=-1), insert("0", "Oval", (30000, 0), sx=2)]
    out += [insert("Boards", "Board", (40000, 0)), insert("Boards", "*U1", (42000, 0))]
    out.append(hatch("Floors", (0, 10000), (4000, 13000), "ANSI31", hole=((1000, 11000), (2000, 12000))))
    out.append(dimension("Dimensions", (0, 0), (6000, 300), (3000, -900), turn=0, block="*D1"))
    out.append(dimension("Dimensions", (0, 0), (3000, 4000), (1500, 2200), words="5200"))
    out.append(dimension("Dimensions", (0, 0), (0, 4000), (-500, 2000), turn=90))
    out.append(dimension("Hidden", (0, 0), (3000, 0), (1500, -300), words="9999"))
    blocks = [
        block("Pump", line("0", (0, 0), (400, 0)), circle("0", (200, 0), 100), box("Columns", (0, -50), (50, 50))),
        block("Plan", arc("Doors", (0, 0), 900, 0, 90)),
        block("Oval", circle("Doors", (0, 0), 500)),
        block("*D1", line("Dimensions", (0, -800), (6000, -800)), mtext("Dimensions", (3000, -900), r"\A1;6000")),
        block("Board", box("0", (0, 0), (400, 200))),
        block("*U1", box("0", (0, 0), (900, 200))),
    ]
    record = lambda handle, name, *more: pairs(0, "BLOCK_RECORD", 5, handle, 2, name, 70, 0, *more)
    tables = pairs(0, "LAYER", 5, "3D", 2, "Hidden", 70, 0, 62, -7) + record("3B", "*U1", 1001, "AcDbBlockRepETag", 1005, "3C", 1001, "AcDbBlockRepBTag", 1070, 1, 1005, "3A") + record("3A", "Board")
    return out, blocks, tables


def main():
    write("wall.dxf", wall())
    write("wall_turned.dxf", wall(move=turned))
    write("wall_metres.dxf", wall(scale=0.001), units=6)
    write("wall_no_units.dxf", wall(), units=None)
    entities, blocks = plan()
    write("plan.dxf", entities, blocks)
    write("single_line.dxf", [line("Walls", (0, 0), (3000, 0))])
    no_jambs = [e for e in wall() if not any(e == line("Walls", (x, 0), (x, -200)) for x in (2000, 3500))]
    write("no_jambs.dxf", [e for e in no_jambs if "Windows" not in e])
    write("arc_wall.dxf", [arc("Walls", (0, 0), 3000, 0, 90), arc("Walls", (0, 0), 3200, 0, 90)])
    write("three_lines.dxf", [line("Walls", (0, y), (3000, y)) for y in (0, 200, 400)])
    write("unsupported.dxf", wall() + [pairs(0, "MLINE", 8, "Walls", 10, 100, 20, 2000), pairs(0, "ACME_WALL", 8, "Walls", 10, 900, 20, 2000)])
    write("piers.dxf", piers())
    write("triangle.dxf", triangle())
    write("wings.dxf", wings())
    write("house.dxf", house())
    write("hatched.dxf", hatched())
    write("joints.dxf", joints())
    write("breaks.dxf", breaks())
    entities, blocks, tables, tabs = sheets()
    write("sheets.dxf", entities, blocks, tables=tables, objects=tabs)
    entities, blocks, tables = objects()
    write("objects.dxf", entities, blocks, tables=tables)
    # They take the makers of this file.
    import russian
    import written

    written.main()
    russian.main()


if __name__ == "__main__":
    main()
