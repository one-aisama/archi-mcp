"""Sample drawings about what is written on them: marks and sizes of openings, tables, stamps, dimensions, levels.

Everything here is invented. `make.py` writes these files with the others.
"""

from make import arc, block, body, box, circle, dimension, hatch, layout, line, num, pairs, poly, wall, write


def word(layer, at, value, height=250, turn=0, middle=False):
    """`middle` puts the middle of the text at the point instead of its left lower corner."""
    out = pairs(0, "TEXT", 8, layer, 10, num(at[0]), 20, num(at[1]), 40, height, 1, value, 50, turn)
    return out + (pairs(72, 1, 11, num(at[0]), 21, num(at[1]), 73, 2) if middle else "")


def leader(layer, *points):
    """From the arrow to the words."""
    return pairs(0, "LEADER", 8, layer, 76, len(points)) + "".join(pairs(10, num(x), 20, num(y)) for x, y in points)


def pierced(y, *gaps, end=12000):
    """A wall 300 thick along X with its upper face at `y`, broken by these openings."""
    edges = [0, *(x for gap in gaps for x in gap), end]
    return [box("Walls", (a, y), (b, y - 300)) for a, b in zip(edges[::2], edges[1::2])]


def marks():
    """Four walls with marks. The first: marks and heights beside the openings. The second: a leader with two lines of
    words, a leader drawn by plain lines, numbers in circles; the numbers of rooms stand in larger circles far from the
    openings. The third: a mark without an opening, two marks of one opening, a size alone, words on both sides of a
    turned wall. Pipes, switches and lintels are not marks."""
    m = "Door and window marks"
    out = pierced(0, (1000, 2500), (4000, 4900), (7000, 7800), (10000, 11000))
    out += [word(m, (1400, 200), "W-1"), word(m, (4000, -700), "D-2 900x2100"), word(m, (7000, -700), "D-2 900x2100")]
    out += [word(m, (9500, 150), "opening h = 2070", 100), word(m, (3000, 150), "DN 50"), word(m, (5500, 150), "h = 300 (socket)", 100)]

    out += pierced(6000, (2000, 3500), (6000, 7210), (10000, 10900))
    out += [leader(m, (2700, 6000), (3600, 7500), (4700, 7500)), word(m, (3650, 7560), "W-3.5"), word(m, (3650, 7200), "1400x1500")]
    out += [line(m, (8000, 8000), (9200, 8000)), line(m, (8000, 8000), (6600, 5990)), word(m, (8050, 8060), "W-3")]
    out += [circle(m, (10450, 7000), 250), word(m, (10450, 7000), "1", middle=True), line(m, (10450, 6750), (10450, 6100))]

    out += pierced(12000, (2000, 2900), (6000, 6800))
    for at, name in ((2450, 12700), "1"), ((6400, 12700), "2"):
        out += [circle(m, at, 250), word(m, at, name, middle=True)]
    for at, name in ((4000, 9500), "1"), ((8000, 9500), "2"):
        out += [circle(m, at, 700), word(m, at, name, 350, middle=True)]

    out += pierced(18000, (2000, 3500), (5000, 6500))
    out += [word(m, (2200, 18200), "W-4"), word(m, (2500, 17200), "W-5"), word(m, (5000, 18200), "1500x1400")]
    out.append(word(m, (9000, 19000), "D-7"))

    # A wall along Y, its left face at x = 15000.
    out += [box("Walls", (15000, 0), (15300, 2000)), box("Walls", (15300, 3200), (15000, 9000))]
    out.append(word(m, (14900, 2300), "Window 1200x1500(h), sill 900", 100, turn=90))
    return out


def para(layer, at, value, height=250):
    """A text of several lines with its middle at the point."""
    return pairs(0, "MTEXT", 8, layer, 10, num(at[0]), 20, num(at[1]), 40, height, 71, 5, 1, value)


def grid(layer, at, widths, heights, cells, k=100, text=2.5, lines=True):
    """A table with its upper left corner at the point, in millimetres of paper times `k`. `cells`: row, column, words,
    then how many rows and columns the cell takes. The lines go around each cell by themselves; without `lines` there
    are none between the rows after the first one, and the words begin at the left."""
    xs = [at[0] + k * sum(widths[:i]) for i in range(len(widths) + 1)]
    ys = [at[1] - k * sum(heights[:i]) for i in range(len(heights) + 1)]
    out, taken = [], set()
    for row, column, words, rows, columns in ((*cell, 1, 1)[:5] if len(cell) == 3 else cell for cell in cells):
        taken |= {(row + i, column + j) for i in range(rows) for j in range(columns)}
        a, b = (xs[column], ys[row]), (xs[column + columns], ys[row + rows])
        if lines or row == 0:
            out.append(box(layer, a, b))
            out.append(para(layer, ((a[0] + b[0]) / 2, (a[1] + b[1]) / 2), words, text * k) if words else "")
        else:
            out.append(word(layer, (a[0] + 2 * k, b[1] + 2 * k), words, text * k))
    empty = [(i, j) for i in range(len(heights)) for j in range(len(widths)) if (i, j) not in taken]
    if lines:
        out += [box(layer, (xs[j], ys[i]), (xs[j + 1], ys[i + 1])) for i, j in empty]
    else:
        out += [box(layer, (xs[j], ys[1]), (xs[j + 1], ys[-1])) for j in range(len(widths))]
    return out


def broken(layer, a, b, *gaps):
    """A level or an upright line without these stretches of its length."""
    k = 0 if a[1] == b[1] else 1
    edges = [a[k], *(v for gap in gaps for v in gap), b[k]]
    point = lambda v: (v, a[1]) if k == 0 else (a[0], v)
    return [line(layer, point(u), point(v)) for u, v in zip(edges[::2], edges[1::2])]


def tables():
    """Two rooms with a window and two doors: their sizes, names and areas stand in the tables beside the plan. One door
    is marked by a number in a small circle, the rooms by numbers in large ones. The specification has rows over its
    whole width and a cell over two rows. Below is a sheet with its frame and a finish schedule right on it.
    The other sheet is on paper: its table has no lines between the rows. A word stands inside the body of a wall."""
    w, m, t = "Walls", "Door and window marks", "Tables"
    window, door = (600, 2000), (4000, 4900)
    plan = broken(w, (-100, -100), (6100, -100), window, door) + broken(w, (100, 100), (2450, 100), window) + broken(w, (2550, 100), (5900, 100), door)
    plan += [line(w, (x, -100), (x, 100)) for x in (*window, *door)]
    plan += [poly(w, [(6100, -100), (6100, 4100), (-100, 4100), (-100, -100)]), poly(w, [(100, 100), (100, 3900), (2450, 3900)]), poly(w, [(2550, 3900), (5900, 3900), (5900, 100)])]
    plan += [line(w, (x, 1900), (x, 3900)) for x in (2450, 2550)] + [line(w, (x, 100), (x, 1000)) for x in (2450, 2550)]
    plan += [line(w, (2450, y), (2550, y)) for y in (1000, 1900)]
    plan += [word(m, (900, -500), "W-1"), word(m, (4200, -500), "D-2"), circle(m, (2900, 1450), 250), word(m, (2900, 1450), "1", middle=True)]
    for x, name in ((1275, "1"), (4225, "2")):
        plan += [circle(m, (x, 2900), 600), word(m, (x, 2900), name, middle=True)]
    plan += [word(m, (700, 1800), "8.93"), word(w, (2800, 3950), "Concrete", 100)]

    rooms = [(0, 0, r"Room\Pnum-\Pber"), (0, 1, "Name"), (0, 2, r"Area,\Pm2"), (0, 3, r"Room\Ptype")]
    rooms += [(1, 0, "1"), (1, 1, "Kitchen"), (1, 2, "8.9"), (2, 0, "2"), (2, 1, "Living room"), (2, 2, "13.9"), (3, 1, "Total"), (3, 2, "22.8")]
    plan += [word(t, (22000, 10300), "Room schedule", 500), *grid(t, (20000, 10000), (15, 80, 20, 10), (15, 8, 8, 8), rooms)]
    heads = ("Mark", "Model", "Description", "Qty", r"Mass\Pof one, kg", r"Re-\Pmarks")
    spec = [(0, i, name) for i, name in enumerate(heads)] + [(1, 0, "Windows", 1, 6), (3, 0, "Doors", 1, 6)]
    spec += [(2, 0, "W-1"), (2, 1, "EN 14351-1"), (2, 2, "Casement 1400x1500"), (2, 3, "1")]
    spec += [(4, 0, "1"), (4, 1, "EN 14351-2", 2, 1), (4, 2, "Door leaf 900x2100"), (4, 3, "1"), (5, 0, "D-2"), (5, 2, "Door 800x2000(h)"), (5, 3, "1")]
    plan += [word(t, (22000, 4300), "Schedule of doors and windows", 500), *grid(t, (20000, 4000), (15, 60, 65, 10, 15, 20), (15, 8, 8, 8, 8, 8), spec)]

    low = -50000
    plan += [box("Frame", (0, low), (42000, low + 29700)), box("Frame", (2000, low + 500), (41500, low + 29200))]
    finish = [(0, 0, r"Name or number\Pof the room", 2, 1), (0, 1, "Finish of the room", 1, 4), (0, 5, "Remarks", 2, 1)]
    finish += [(1, 1, "Ceiling"), (1, 2, r"Area,\Pm2"), (1, 3, "Walls"), (1, 4, r"Area,\Pm2")]
    finish += [(2, 0, "Kitchen"), (2, 1, "Paint"), (2, 2, "8.9"), (2, 3, "Tiles"), (2, 4, "30.1"), (3, 0, "Living room"), (3, 1, "Paint"), (3, 2, "12.7"), (3, 3, "Wallpaper"), (3, 4, "36.2")]
    top = low + 500 + 5500 + 3600
    plan += [word(t, (27000, top + 300), "Finish schedule", 350), *grid(t, (23000, top), (45, 40, 15, 40, 15, 30), (8, 12, 8, 8), finish)]

    paper = [(0, 0, "Sheet"), (0, 1, "Title"), (0, 2, "Remarks")]
    paper += [(1, 0, "1"), (1, 1, "General notes"), (2, 0, "2"), (2, 1, "Level 1 plan. Room schedule."), (3, 1, "Finishes"), (4, 0, "3"), (4, 1, "Section 1-1"), (4, 2, "Rev. 1")]
    sheet = [word("0", (60, 262), "List of drawings", 5), *grid("0", (20, 255), (15, 140, 30), (15, 8, 8, 5, 8), paper, k=1, lines=False)]
    return plan, sheet


def ends():
    """Doors between the end of a wall and the side of another one. A wall 200 along X; walls 120 come up to it from
    below: one stops 900 before it with a mark beside the break, the next one is not closed at the end, the third has a
    door leaf on the layer of doors, the fourth simply ends 900 before it. To the right two axes end beside the edges of a
    wide opening: one near the wall, the other 1500 before it. Further a door 900 stands between the end of a wall 400 and
    the foot of a partition 120 on the same line."""
    w, m = "Walls", "Door and window marks"
    out = [box(w, (0, 0), (12000, 200))]
    for x, closed in ((2000, True), (5000, False), (8000, True), (11000, True)):
        a, b = (x, -4000), (x + 120, -900)
        out.append(box(w, a, b) if closed else poly(w, [(a[0], b[1]), a, (b[0], a[1]), b]))
    out += [word(m, (2300, -600), "D-1"), word(m, (5300, -600), "D-2")]
    out += [line("Doors", (8060, 0), (8960, 0)), line("Doors", (8060, -40), (8960, -40)), line("Doors", (8960, 0), (8960, -40))]
    out += [box(w, (20000, 0), (22000, 200)), box(w, (24800, 0), (28000, 200))]
    for x, end, name in ((22005, -100, "1"), (24805, -1500, "2")):
        out += [line("Axes", (x, -4000), (x, end)), bubble((x, -4400), name)]
    out += [box(w, (30000, 0), (32000, 400)), line("Doors", (32000, 60), (32900, 60))]
    out.append(poly(w, [(32900, 0), (33320, 0), (33320, 3000), (33200, 3000), (33200, 120), (32900, 120)], closed=True))
    return out


def bubble(at, name):
    return circle("Axes", at, 400) + word("Axes", at, name, middle=True)


def level(at, value, words):
    """A level mark: the arrow touches the level at the point, the words stand over a shelf."""
    (x, y), l = at, "Level marks"
    out = [line(l, (x, y), (x - 150, y + 150)), line(l, (x, y), (x + 150, y + 150)), line(l, (x, y), (x, y + 500)), line(l, (x, y + 500), (x + 1500, y + 500))]
    return [*out, line(l, (x - 1100, y), (x + 300, y)), word(l, (x + 50, y + 550), words)]


def section():
    """A plan of the second storey 6000 x 4000 by the axes, walls 200, with its axes and dimensions: one number of the
    chain is wrong. To the right of it a section along the letters: the zero lies at y = -8000, slabs 200 under floors of
    50 at 0, +3.300 and +6.600; a hung ceiling 300 below the upper slab; six level marks in a column."""
    w, d, s = "Walls", "Dimensions", "Section"
    out = [box(w, (-100, -100), (6100, 4100)), box(w, (100, 100), (5900, 3900))]
    for x, name in ((0, "1"), (6000, "2")):
        out += [line("Axes", (x, -2000), (x, 5000)), bubble((x, -2400), name)]
    for y, name in ((0, "A"), (4000, "B")):
        out += [line("Axes", (-2000, y), (7000, y)), bubble((-2400, y), name)]
    out.append(word("Labels", (0, 6000), "Level 2 plan at +3.300", 500))
    out += [dimension(d, (a, 0), (b, 0), ((a + b) / 2, -1000), turn=0, words=words) for a, b, words in ((0, 2000, "2000"), (2000, 3500, "1500"), (3500, 6000, "2600"))]
    out += [dimension(d, (0, -2000), (6000, -2000), (3000, -1500), turn=0, words="6000"), dimension(d, (-1000, 0), (-1000, 4000), (-1500, 2000), turn=90, words="4000")]

    zero = -8000
    for x, name in ((20000, "A"), (24000, "B")):
        out += [line("Axes", (x, zero - 1500), (x, zero + 7500)), bubble((x, zero - 1900), name)]
        out += [line(s, (x + side, zero - 250), (x + side, zero + 6350)) for side in (-100, 100)]
    for floor in (0, 3300, 6600):
        out.append(line(s, (20100, zero + floor), (23900, zero + floor)))
        out += [line(s, (19900, zero + floor - under), (24100, zero + floor - under)) for under in (50, 250)]
    out.append(line(s, (20100, zero + 6050), (23900, zero + 6050)))
    for value, words in ((-450, "-0.450"), (0, "%%p0.000"), (900, "+0.900"), (2400, "+2.400"), (3300, "+3.300"), (6600, "+6.600")):
        out += level((26500, zero + value), value, words)
    out.append(word("Labels", (20500, zero - 3500), "Section 1-1", 500))
    return out


def row():
    """A facade and two sections of a house 6000 x 4000 in a row, each with its axes under it, its title over it and its three
    level marks at one side: between the facade and the first section stand the marks of both, between the sections there
    are 2400. A line of the ground and one at the second floor run through all of them. The facade has belts where a section
    has slabs. The slabs are 200 under floors of 50 in the first section and 160 under floors of 100 in the second one.
    Under them is a row of two sections without titles, with marks at both sides and lines through both at every level."""
    w, out = "Walls", [line("Ground", (-1500, y), (29500, y)) for y in (-450, 3300)]
    for x0, wide, names, title, layers, mark in ((0, 6000, "12", "Elevation 1-2", (50, 250), 7500), (14000, 4000, "AB", "Section 1-1", (50, 250), 12500), (20600, 6000, "12", "Section 2-2", (100, 260), 28000)):
        for x, name in ((x0, names[0]), (x0 + wide, names[1])):
            out += [line("Axes", (x, -1500), (x, 7500)), bubble((x, -1900), name)]
        out += [line(w, (x, -450), (x, 6600)) for x in (x0 - 100, x0 + wide + 100)]
        for floor in (0, 3300, 6600):
            out += [line(w, (x0 - 100, floor - under), (x0 + wide + 100, floor - under)) for under in (0, *layers)]
            out += level((mark, floor), floor, f"{'+' if floor else ''}{floor // 1000}.{floor % 1000:03}")
        out.append(word("Labels", (x0 + wide / 2 - 1500, 8500), title, 500))
    y = -20000
    out += [line("Ground", (-3000, y + up), (25000, y + up)) for up in (0, 3000, 6000)]
    for x0, wide, thick in ((0, 6000, 180), (15000, 5000, 220)):
        out += [line(w, (x, y - 300), (x, y + 6000)) for x in (x0, x0 + wide)]
        for up in (0, 3000, 6000):
            out += [line(w, (x0, y + up - under), (x0 + wide, y + up - under)) for under in (80, 80 + thick)]
            for x in (x0 - 1800, x0 + wide + 1200):
                out += level((x, y + up), up, f"{'+' if up else ''}{up // 1000}.000")
    return out


def by_sizes():
    """The example wall drawn in metres with its sizes in millimetres."""
    sizes = [((0, 2), "2000"), ((2, 3.5), "1500"), ((3.5, 6), "2500"), ((0, 6), "6000")]
    return [e.replace(pairs(40, 100), pairs(40, 0.1)) for e in wall(scale=0.001)] + [dimension("Dimensions", (a, 0), (b, 0), ((a + b) / 2, -0.5), turn=0, words=words) for (a, b), words in sizes]


def frame():
    """A house 12000 x 6000 on six columns 400 hatched by `SOLID`, with walls 300 between them, flush with the outer faces
    of the columns, and a partition 120 with a door between the two middle ones. The lower wall of the second bay is two
    bodies drawn 4 aside of one another; the upper wall of the first bay is two bodies 150 hatched alike; the faces of the
    upper wall run on through its window. In the rooms stand a turned column 500 and a round one 400 of their own layer.
    To the right is a legend: samples of both kinds of walls, a column and a door that is on a layer nobody asks for."""
    w, b, c = "Walls", "ANSI31", "Columns"
    out = []
    for x in (0, 6000, 12000):
        for y in (0, 6000):
            out += body(w, (x - 200, y - 200), (x + 200, y + 200), "SOLID")
    for x0, x1, low in ((200, 2000, -200), (3500, 5800, -200), (6200, 9000, -200), (9000, 11800, -204)):
        out += body(w, (x0, low), (x1, low + 300), b)
    for low in (5900, 6050):
        out += body(w, (200, low), (5800, low + 150), b)
    out += [hatch(w, (6200, 5900), (8000, 6200), b), hatch(w, (9500, 5900), (11800, 6200), b)]
    out += [line(w, (6200, y), (11800, y)) for y in (5900, 6200)] + [line(w, (x, 5900), (x, 6200)) for x in (8000, 9500)]
    for x in (-200, 11900):
        out += body(w, (x, 200), (x + 300, 5800), b)
    for y0, y1 in ((200, 2500), (3400, 5800)):
        out += body(w, (5940, y0), (6060, y1), "ANSI37")
    out += [line("Windows", (x0, y + k), (x1, y + k)) for x0, x1, y in ((2000, 3500, -50), (8000, 9500, 6050)) for k in (-30, 30)]
    k, s = 250 * 2**0.5, 3000
    out += [poly(c, [(s - k, 3000), (s, 3000 - k), (s + k, 3000), (s, 3000 + k)], closed=True), circle(c, (9000, 3000), 200)]

    out.append(word("Text", (15000, 5000), "Legend:", 250))
    rows = ("Aerated block wall, δ=300", "Brick partition 120 mm", "Concrete column", "Fire door")
    for i, words in enumerate(rows):
        y = 4300 - 700 * i
        out.append(word("Text", (16800, y - 90), f"- {words}", 180))
        if i == 3:
            out.append(box("Doors", (15000, y - 150), (16500, y + 150)))
        else:
            out += body(w if i < 2 else c, (15000 + 600 * (i == 2), y - 150), (16500 - 600 * (i == 2), y + 150), (b, "ANSI37", "SOLID")[i])
    return out


def edges():
    """Lines on the layer of walls that stand beside a wall. A wall 200 glazed nearly along its whole length, the edge of
    the slab 300 before it. At y = 10000 the same, but the inner face is on the layer `Inner walls`. A railing: two
    lines 60 apart with posts, and the edge of a slab 70 beside it. A shaft with a cross in it. Two partitions 100 on the common layer `0`, where a table and
    a circle stand too: only the hatch tells them. Under the first wall is a legend with bare samples of a wall 200 and of
    a partition 120."""
    w, out = "Walls", []
    for y, inner in ((0, w), (10000, "Inner walls")):
        out += [line(w, (0, y - 300), (10000, y - 300)), line(w, (0, y), (10000, y)), line(inner, (0, y + 200), (10000, y + 200))]
        out += [line(w, (x, y - 300), (x, y)) for x in (0, 10000)] + [line(inner, (x, y), (x, y + 200)) for x in (0, 10000)]
        out += [line("Windows", (x0, y + k), (x1, y + k)) for x0, x1 in ((500, 4500), (5000, 9500)) for k in (60, 140)]
    out += [line(w, (15000, y), (18000, y)) for y in (-70, 0, 60)] + [line(w, (x, 0), (x, 60)) for x in (15000, 18000)]
    out += [circle(w, (x, 30), 20) for x in range(15500, 18000, 1000)]
    out += [box(w, (15000, 3000), (15400, 3400)), line(w, (15000, 3000), (15400, 3400)), line(w, (15000, 3400), (15400, 3000))]
    for a, b in (((20000, 0), (24000, 100)), ((22000, 100), (22100, 1500)), ((22000, 2400), (22100, 4000))):
        out += body("0", a, b, "ANSI34")
    out += [box("0", (20500, 1000), (21500, 1800)), *body("0", (23000, 1000), (23600, 1600), "ANSI31"), circle("0", (23000, 3000), 400)]
    out.append(word("Text", (0, -1300), "Legend:", 200))
    for y, thick, words in ((-2000, 200, "Wall with a ribbon window"), (-2700, 120, "Partition of slabs")):
        out += [word("Text", (1500, y - 90), words, 180), box(w, (0, y - thick / 2), (1200, y + thick / 2))]
    return out


def lining():
    """A wall 300 hatched by `ANSI37` with a window drawn as a box of its own, one side of the box askew by 3. From the
    window on goes a lining 150 hatched by `ANSI33`, as the partition 100 is that stands alone. At y = 10000 another wall
    300, whose window is a box 500 deep with a niche. To the right three pieces 150 x 200 on one line, far from one another
    and with nothing between them."""
    w, out = "Walls", []
    for x0, x1, y in ((0, 4000, 0), (5500, 10000, 0), (0, 3000, 10000), (4000, 7000, 10000)):
        out += body(w, (x0, y), (x1, y + 300), "ANSI37")
    out += body(w, (5500, -150), (9000, 0), "ANSI33") + body(w, (3000, 300), (3100, 4300), "ANSI33")
    out += [poly(w, [(4000, 0), (5500, 3), (5500, 300), (4000, 300)], closed=True), box(w, (3000, 10000), (4000, 10500))]
    out += [line("Windows", (x0, y + k), (x1, y + k)) for x0, x1, y in ((4000, 5500, 0), (3000, 4000, 10000)) for k in (120, 180)]
    for y in (0, 2600, 5200):
        out += body(w, (12000, y), (12150, y + 200), "ANSI37")
    return out


def filling(layer, loops, pattern="ANSI33"):
    """One hatch with several outlines."""
    out = pairs(0, "HATCH", 8, layer, 10, 0, 20, 0, 30, 0, 210, 0, 220, 0, 230, 1, 2, pattern, 70, 0, 71, 0, 91, len(loops))
    for points in loops:
        out += pairs(92, 2, 72, 0, 73, 1, 93, len(points)) + "".join(pairs(10, num(x), 20, num(y)) for x, y in points) + pairs(97, 0)
    return out + pairs(75, 0, 76, 1, 52, 0, 41, 1, 77, 0, 78, 1, 53, 45, 43, 0, 44, 0, 45, -50, 46, 50, 79, 0, 98, 0)


def shape(layer, points, pattern="ANSI33"):
    """A hatched body of any form with its sides."""
    return [poly(layer, points, closed=True), filling(layer, [points], pattern)]


def bodies():
    """A house 10000 x 7000 with walls 400 and partitions 100, all of them bodies hatched alike. In the lower wall a niche
    40 deep is filled with a body of its own, and a pilaster 250 x 1000 stands beside it. Upper left a window 2800 is a box
    without a hatch between two piers shorter than the wall is thick. Upper right the wall ends in a body with a slanted
    side. In the middle two partitions make a corner, and a door 900 stands beyond it, up to the side of a third one."""
    w, out = "Walls", []
    out += shape(w, [(0, 0), (2000, 0), (2000, 40), (2600, 40), (2600, 0), (10000, 0), (10000, 400), (0, 400)])
    out += shape(w, [(8000, 5600), (8800, 5000), (9600, 5000), (9600, 6000), (8000, 6000)])
    for a, b in (((2000, 0), (2600, 40)), ((6000, 400), (7000, 650)), ((0, 400), (400, 7000)), ((400, 6600), (600, 7000)), ((3400, 6600), (3700, 7000)),
                 ((3700, 400), (3900, 1000)), ((3700, 1900), (3900, 7000)), ((3900, 5600), (8000, 6000)), ((9600, 400), (10000, 6000)),
                 ((3900, 3000), (7100, 3100)), ((7000, 3100), (7100, 5600)), ((7000, 2000), (9600, 2100))):
        out += body(w, a, b, "ANSI33")
    out += [box(w, (600, 6650), (3400, 6980))] + [line("Windows", (600, y), (3400, y)) for y in (6780, 6850)]
    out += [line("Doors", (x, 1000), (x, 1900)) for x in (3760, 3840)]
    return out + [line("Doors", (7050, 2960), (7910, 2960)), arc("Doors", (7050, 2960), 860, 270, 360)]


def filled():
    """A wall 400 of concrete. Two openings 1000 wide are filled up with bricks 200 thick, and so are 1400 of the third one,
    2300 wide: a door 900 stands in the rest of it, and a partition 100 comes up to the bricks. To the right the wall has a
    niche 1500 wide and 150 deep."""
    w, out = "Walls", []
    for a, b, pattern in ((0, 2000, "ANSI33"), (2000, 3000, "ANSI37"), (3000, 4000, "ANSI33"), (4000, 5000, "ANSI37"), (5000, 6000, "ANSI33"), (6900, 8300, "ANSI37")):
        out += body(w, (a, 0), (b, 400 if pattern == "ANSI33" else 200), pattern)
    out += shape(w, [(8300, 0), (12000, 0), (12000, 400), (11500, 400), (11500, 250), (10000, 250), (10000, 400), (8300, 400)])
    out += body(w, (7000, 200), (7100, 3000), "ANSI37")
    return out + [line("Doors", (6000, y), (6900, y)) for y in (60, 100)]


def parted():
    """A house 9000 x 7000 with walls 400, hatched all at once: the axes that run along the lower and the left walls part
    the hatch, and nothing else is drawn there. The inner face of the right wall steps aside by 12 along its length. In
    the lower wall a window 1500 is 300 from the corner, where the wall is thicker. Between a stub 200 long and a pier 250
    long, made of two bodies, a door 800 stands in a wall 300; over the pier is a shaft 800 x 1300, and from it a
    partition 100 goes on."""
    w = "Walls"
    loops = [
        [(0, 0), (6500, 0), (6500, 150), (0, 150)],
        [(0, 150), (6500, 150), (6500, 400), (4300, 400), (4300, 600), (4000, 600), (4000, 400), (150, 400), (0, 400)],
        [(0, 400), (150, 400), (150, 7000), (0, 7000)],
        [(150, 400), (400, 400), (400, 6600), (150, 6600)],
        [(150, 6600), (400, 6600), (8606, 6600), (9000, 6600), (9000, 7000), (150, 7000)],
        [(8000, 0), (9000, 0), (9000, 6600), (8606, 6600), (8594, 800), (8300, 800), (8300, 400), (8000, 400)],
    ]
    out = [filling(w, loops, "ANSI37"), *body(w, (4000, 1400), (4180, 1650), "ANSI33"), *body(w, (4180, 1400), (4300, 1650), "ANSI37")]
    out += body(w, (3900, 1650), (4700, 2950), "ANSI33") + body(w, (4200, 2950), (4300, 6600), "ANSI33")
    out += [line("Windows", (6500, y), (8000, y)) for y in (180, 240)] + [line("Doors", (x, 600), (x, 1400)) for x in (4120, 4160)]
    return out


def net():
    """Two houses 9000 x 7000 with walls 300 and partitions 100 on the axes 1–3 and A–C, which cross one another as the
    lines of a table do; the marks of windows and the names of rooms stand in its cells. In the first house the names are
    words that begin headers of tables. To the right is a list without a header and a title."""
    w, m, out = "Walls", "Door and window marks", []
    for x0, names in ((0, ("Manifolds", "Cat. B4")), (20000, ("Kitchen", "Living room"))):
        at = lambda x, y: (x0 + x, y)
        for x, name in ((0, "1"), (4500, "2"), (9000, "3")):
            out += [line("Axes", at(x, -2000), at(x, 8500)), bubble(at(x, -2400), name)]
        for y, name in ((0, "A"), (3500, "B"), (7000, "C")):
            out += [line("Axes", at(-2000, y), at(10500, y)), bubble(at(-2400, y), name)]
        windows, door = ((1500, 3000), (6000, 7500)), (1000, 1900)
        out += broken(w, at(-150, -150), at(9150, -150), *(tuple(x0 + x for x in gap) for gap in windows))
        out += broken(w, at(150, 150), at(4450, 150), tuple(x0 + x for x in windows[0])) + broken(w, at(4550, 150), at(8850, 150), tuple(x0 + x for x in windows[1]))
        out += [line(w, at(x, -150), at(x, 150)) for gap in windows for x in gap]
        out.append(poly(w, [at(9150, -150), at(9150, 7150), at(-150, 7150), at(-150, -150)]))
        out += [poly(w, [at(4550, 6850), at(8850, 6850), at(8850, 150)]), poly(w, [at(150, 3550), at(150, 6850), at(4450, 6850)]), line(w, at(150, 150), at(150, 3450))]
        # The partition along the axis 2 with its door, and the one along B that stops at it.
        out += [line(w, at(4550, a), at(4550, b)) for a, b in ((150, door[0]), (door[1], 6850))]
        out += [line(w, at(4450, a), at(4450, b)) for a, b in ((150, door[0]), (door[1], 3450), (3550, 6850))]
        out += [line(w, at(4450, y), at(4550, y)) for y in door] + [line(w, at(150, y), at(4450, y)) for y in (3450, 3550)]
        out += [word(m, at(1900, 400), "W-2"), word(m, at(6400, 400), "W-2"), word(m, at(4700, 1350), "D-1")]
        out += [word(m, at(x, 5000), name) for x, name in zip((1000, 5500), names)]
    return out + grid("Tables", (40000, 6000), (20, 30, 20), (8, 8, 8), [(0, 0, "W-2"), (0, 1, "1500x1400"), (0, 2, "4"), (1, 0, "D-1"), (1, 1, "900x2100"), (1, 2, "2"), (2, 0, "D-2"), (2, 1, "800x2100"), (2, 2, "1")])


def hall():
    """Four rooms and a hall 2800 wide between them in walls of 200. The walls between the rooms stop at both sides of the
    hall. Beside them two doors open into the hall, and their marks stand in it."""
    w, d, out = "Walls", "Doors", [box("Walls", (-100, -100), (12100, 8100))]
    left, right = (4400, 5300), (2700, 3600)
    gaps = {3900: left, 4100: left, 6900: right, 7100: right}
    for x0, x1, y0, y1 in ((100, 3900, 100, 3900), (100, 3900, 4100, 7900), (4100, 6900, 100, 7900), (7100, 11900, 100, 3900), (7100, 11900, 4100, 7900)):
        out += [line(w, (x0, y), (x1, y)) for y in (y0, y1)]
        for x in (x0, x1):
            out += broken(w, (x, y0), (x, y1), *(gap for at, gap in gaps.items() if at == x and y0 < gap[0] < y1))
    out += [line(w, (x, y), (x + 200, y)) for x, gap in ((3900, left), (6900, right)) for y in gap]
    out += [line(d, (4100, 4400), (5000, 4400)), arc(d, (4100, 4400), 900, 0, 90), line(d, (6900, 3600), (6000, 3600)), arc(d, (6900, 3600), 900, 180, 270)]
    return out + [word("Door and window marks", (4400, 4700), "D-1"), word("Door and window marks", (6000, 3000), "D-1")]


def boxes():
    """A wall 380 whose faces run on over its openings: only the hatch tells what is solid, and the jambs are drawn on a layer
    of their own. Two windows of 900 and a door of 1500 between them, with piers of 100. The place that the hatch leaves for a
    text has no jambs, and the concrete in the wall has a hatch of its own."""
    w, out = "Walls", [box("Walls", (0, 0), (14000, 380))]
    for a, b in ((0, 1000), (1900, 2000), (3500, 3600), (4500, 6000), (6700, 8000), (9200, 14000)):
        out.append(hatch(w, (a, 0), (b, 380), "ANSI31"))
    out += [line("Reveals", (x, 0), (x, 380)) for x in (1000, 1900, 2000, 3500, 3600, 4500, 8000, 9200)]
    return out + [word("Labels", (6100, 100), "KR-1", 180), hatch("Concrete", (8000, 0), (9200, 380), "AR-CONC")]


def solid(points, *open_sides):
    """A filled body with its sides, but for those that are named by their numbers."""
    w = "Walls"
    sides = [line(w, a, b) for i, (a, b) in enumerate(zip(points, [*points[1:], points[0]])) if i not in open_sides]
    return [filling(w, [points], "SOLID"), *sides]


def bar(x0, y0, x1, y1, *open_sides):
    """The sides go from the lower one round to the left one."""
    return solid([(x0, y0), (x1, y0), (x1, y1), (x0, y1)], *open_sides)


def cottage():
    """A house 12000 x 8000 between its axes as a building model prints it: everything is filled alike. The walls are 400
    thick with columns 400 x 400 in them, and three of them are covered with a layer 150 thick. The dining room and the
    living room lie in one place: the partition between them ends 2800 before the lower wall. The front door of the living
    room stands in a wide opening that nobody named. A stub 400 long and a door 900 part the bedroom from the hall, and a
    thin rail has a face on the line of that stub. The doors are on the layer of the partitions, with leaves 40 thick. In the hall stand seven steps and two of the upper flight."""
    out = []
    posts = [(0, 0), (0, 4000), (0, 8000), (12000, 0), (12000, 8000)]
    for x, y in posts:
        out += [box("Columns", (x - 200, y - 200), (x + 200, y + 200)), filling("Columns", [[(x - 200, y - 200), (x + 200, y - 200), (x + 200, y + 200), (x - 200, y + 200)]], "SOLID")]
    # The left wall with two windows and the layer before it.
    for a, b in ((200, 1000), (2600, 3800), (4200, 5000), (6600, 7800)):
        out += bar(-200, a, 200, b)
    for a, b in ((-350, 1000), (2600, 5000), (6600, 8200)):
        out += bar(-350, a, -200, b, 1)
    # The lower wall: a door with a window beside it, 1500 wide together, and a window.
    for a, b in ((200, 3300), (4800, 8000), (9500, 11800)):
        out += bar(a, -200, b, 200)
    for a, b in ((-200, 3300), (4800, 8000), (9500, 12200)):
        out += bar(a, -350, b, -200, 2)
    out += bar(11800, 200, 12200, 7800) + bar(12200, -350, 12350, 8200, 3) + bar(200, 7800, 11800, 8200)
    for y0, y1 in ((1000, 2600), (5000, 6600)):
        out += [line("Windows", (x, y0), (x, y1)) for x in (-200, -160, -120)]
    out += [line("Windows", (8000, y), (9500, y)) for y in (-200, -160, -120)]
    # Partitions of 100.
    out += bar(2950, 3000, 3050, 7800) + bar(4950, 200, 5050, 5000) + bar(4950, 5900, 5050, 7800)
    d = "Partitions"
    leaf = lambda a, b, far: [line(d, a, far(a)), line(d, b, far(b)), line(d, a, b), line(d, far(a), far(b))]
    out += [*leaf((4950, 5000), (4950, 5040), lambda p: (p[0] - 900, p[1])), arc(d, (4950, 5000), 900, 90, 180)]
    # The door of the front with its leaf and the window beside it, on layers of other things.
    out += [line(d, (3300, -200), (3300, -1200)), arc(d, (3300, -200), 1000, 270, 360)]
    out += [box("Other", (4300, -200), (4800, -130)), line(d, (4300, -165), (4800, -165))]
    # The bedroom: its left wall, the stub on it, the door, and the corner with the next wall.
    out += [filling("Walls", [[(6950, 200), (7050, 200), (7050, 2900), (6950, 2900)]], "SOLID"), line("Walls", (6950, 200), (6950, 2950)), line("Walls", (7050, 200), (7050, 2900))]
    out.append(filling("Walls", [[(6950, 2900), (7450, 2900), (7450, 3000), (6950, 3000)], [(8350, 2900), (8550, 2900), (8550, 3000), (8350, 3000)]], "SOLID"))
    out += [line("Walls", a, b) for a, b in (((7050, 2900), (7450, 2900)), ((7450, 2900), (7450, 3000)), ((7450, 3000), (6950, 3000)), ((8350, 3000), (8350, 2900)), ((8350, 2900), (8550, 2900)), ((8550, 2900), (8550, 3000)), ((8450, 3000), (8350, 3000)))]
    out += [filling("Walls", [[(5050, 2950), (6950, 2950), (6950, 3000), (5050, 3000)]], "SOLID"), line("Walls", (5050, 2950), (6950, 2950)), line("Walls", (6950, 3000), (5050, 3000))]
    out += [*leaf((7450, 2900), (7490, 2900), lambda p: (p[0], p[1] - 900)), arc(d, (7450, 2900), 900, 270, 360)]
    out += bar(8450, 3000, 8550, 5000, 0) + bar(8450, 5900, 8550, 7800) + bar(8550, 3450, 11800, 3550)
    out += [*leaf((8550, 5000), (8550, 5040), lambda p: (p[0] + 900, p[1])), arc(d, (8550, 5000), 900, 0, 90)]
    # The stair: the lower flight goes up, the upper one to the right.
    out += [line("Walls", (5050, 4000 + 300 * i), (6150, 4000 + 300 * i)) for i in range(7)] + [line("Walls", (x, 5850), (x, 6950)) for x in (6150, 6450)]
    for at, lines, area in (((1500, 5500), ("Dining room",), "21.2"), ((4000, 6500), ("Living room",), "14.6"), ((9500, 1500), ("Bedroom",), "14.6"), ((10000, 6500), ("Store room", "for things"), "13.8"), ((7200, 7300), ("Hall",), "16.3")):
        for i, words in enumerate((*lines, area + " m2")):
            out.append(word("Rooms", (at[0], at[1] - 350 * i), words, 200, middle=True))
    return out


def write_tables(name, plan, sheet):
    """The plan in the model, the list of drawings on its paper sheet."""
    record = pairs(0, "BLOCK_RECORD", 5, "1B", 2, "*Paper_Space0", 70, 0)
    write(name, plan, [block("*Paper_Space0", *sheet)], tables=record, objects=layout("A-1", "1B", 1))


def main():
    write("cottage.dxf", cottage())
    write("boxes.dxf", boxes())
    write("hall.dxf", hall())
    write("net.dxf", net())
    write("parted.dxf", parted())
    write("filled.dxf", filled())
    write("lining.dxf", lining())
    write("bodies.dxf", bodies())
    write("frame.dxf", frame())
    write("edges.dxf", edges())
    write("marks.dxf", marks())
    write("section.dxf", section())
    write("row.dxf", row())
    write("no_units_by_sizes.dxf", by_sizes(), units=None)
    write("wrong_units_by_sizes.dxf", by_sizes())
    write_tables("tables.dxf", *tables())
    write("ends.dxf", ends())
