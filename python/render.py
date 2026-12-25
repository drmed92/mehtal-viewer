"""Draws the views as Pillow images. The 3D ones are ray cast with numpy, so no
graphics card, OpenGL or Java3D is needed."""
import math

import numpy as np
from PIL import Image, ImageDraw, ImageFont

from mesh import energy_text, number_text

EMPTY = (90, 90, 90)                                    # cells without a value
AXIS_COLORS = ((255, 70, 70), (70, 230, 70), (110, 110, 255))


def _ramp(*stops):
    at = np.linspace(0, len(stops) - 1, 256)
    return np.stack([np.interp(at, range(len(stops)), c) for c in zip(*stops)], 1).round().astype(np.uint8)


COLORMAPS = {
    "RAINBOW": _ramp((0, 0, 128), (0, 255, 255), (0, 255, 0), (255, 255, 0), (255, 0, 0), (128, 0, 0)),
    "PLUS_MINUS": _ramp((0, 255, 255), (0, 0, 255), (0, 0, 0), (255, 0, 0), (255, 255, 0)),
    "RED_BLUE": _ramp((0, 0, 255), (255, 255, 255), (255, 0, 0)),
    "BLACK_WHITE": _ramp((0, 0, 0), (255, 255, 255)),
    "WHITE_BLACK": _ramp((255, 255, 255), (0, 0, 0)),
}
CENTRED = ("PLUS_MINUS", "RED_BLUE")                    # these two always have 0 in the middle
dpi = 1.0                                               # Windows display scaling, set by the application


def font(size=12):
    try:
        return ImageFont.truetype("segoeui.ttf", round(size * dpi))
    except OSError:
        return ImageFont.load_default(size * dpi)


class Scale:
    """Maps values to colours, linearly or, with `decades`, logarithmically below the maximum."""

    def __init__(self, low, high, colormap="RAINBOW", decades=None):
        self.colors = COLORMAPS[colormap]
        low, high = (min(max(end, -1e150), 1e150) for end in (low, high))     # so that nothing below overflows
        if colormap in CENTRED:
            high = max(abs(low), abs(high))
            low, decades = -high, None
        if not high - low > 1e-150:                     # a constant mesh still needs a range
            high = low + (abs(low) if abs(low) > 1e-150 else 1.0)
        floor = high / 10 ** min(decades, 300) if decades else 0
        self.log = floor > 1e-300
        self.low, self.high = (floor if self.log else low), high

    def fraction(self, values):
        """Where values fall on the scale, from 0 to 1. NaN stays NaN."""
        if self.log:
            return (np.log10(np.maximum(values, self.low) / self.low) / math.log10(self.high / self.low)).clip(0, 1)
        return ((values - self.low) / (self.high - self.low)).clip(0, 1)

    def value(self, fraction):
        if self.log:
            return self.low * (self.high / self.low) ** fraction
        return self.low + (self.high - self.low) * fraction

    def rgb(self, values):
        fraction = self.fraction(np.asarray(values, float))
        colors = self.colors[np.nan_to_num(fraction * 255).round().astype(np.uint8)]
        colors[np.isnan(fraction)] = EMPTY
        return colors

    def ticks(self, most=20):
        """Round values along the scale, no more than about `most`."""
        if self.log:
            powers = range(math.floor(math.log10(self.low)), math.ceil(math.log10(self.high)) + 1)
            marks = [m * 10.0 ** p for p in powers for m in ((1, 2, 5) if 3 * len(powers) <= most else (1,))]
        else:
            step = 10.0 ** math.floor(math.log10((self.high - self.low) / most))
            step *= next(m for m in (1, 2, 5, 10, 20) if (self.high - self.low) / (m * step) <= most)
            marks = [i * step for i in range(math.ceil(self.low / step), math.floor(self.high / step) + 1)]
        slack = 1e-9 * (self.high - self.low)
        return [m for m in marks if self.low - slack <= m <= self.high + slack]


# ---------------------------------------------------------------- 2D slice and its plot

class Frame:
    """Places a slice on the screen: at zoom 1 it just fits."""

    def __init__(self, size, edges, zoom=1.0, centre=None):
        (self.w, self.h), (u, v) = size, edges
        self.per_cm = zoom * min(self.w / (u[-1] - u[0]), self.h / (v[-1] - v[0]))
        self.u, self.v = centre or ((u[0] + u[-1]) / 2, (v[0] + v[-1]) / 2)

    def to_mesh(self, x, y):
        return self.u + (x - self.w / 2) / self.per_cm, self.v - (y - self.h / 2) / self.per_cm

    def to_screen(self, u, v):
        return self.w / 2 + (u - self.u) * self.per_cm, self.h / 2 - (v - self.v) * self.per_cm


def slice_view(cells, edges, scale, frame, cross=None, grid=False, points=()):
    """The [u, v] cells as a colour map. `cross` is the (u, v) of the cross-hair."""
    us, vs = frame.to_mesh(np.arange(frame.w) + 0.5, np.arange(frame.h) + 0.5)
    i, j = (np.searchsorted(e, at, side="right") - 1 for e, at in zip(edges, (us, vs)))
    inside_u, inside_v = (i >= 0) & (i < cells.shape[0]), (j >= 0) & (j < cells.shape[1])
    colors = scale.rgb(cells).transpose(1, 0, 2)
    picture = np.full((frame.h, frame.w, 3), 240, np.uint8)
    picture[np.ix_(inside_v, inside_u)] = colors[j[inside_v]][:, i[inside_u]]
    if grid:
        for at, inside, across in ((i, inside_u, True), (j, inside_v, False)):
            lines = np.flatnonzero((at[1:] != at[:-1]) & (inside[1:] | inside[:-1])) + 1
            if across:
                picture[np.ix_(inside_v, lines)] = 40
            else:
                picture[np.ix_(lines, inside_u)] = 40
    if cross:
        x, y = (int(c) for c in frame.to_screen(*cross))
        if 0 <= x < frame.w:
            picture[:, x] ^= 128                        # stays visible on any colour
        if 0 <= y < frame.h:
            picture[y] ^= 128
    image = Image.fromarray(picture)
    draw = ImageDraw.Draw(image)
    for u, v, value in points:
        _dot(draw, frame.to_screen(u, v), scale.rgb(value))
    return image


def _dot(draw, at, color):
    x, y = at
    if not (-50 < x < draw.im.size[0] + 50 and -50 < y < draw.im.size[1] + 50):
        return
    for radius, fill in ((6, "black"), (5, "white"), (4, tuple(int(c) for c in color))):
        draw.ellipse((x - radius * dpi, y - radius * dpi, x + radius * dpi, y + radius * dpi), fill)


def plot_view(size, edges, line, here, axis, quantity, log=False, decades=None):
    """The step plot under the slice. `edges` bound the bins of `line`, `here` is the current bin."""
    w, h = size
    image = Image.new("RGB", size, "white")
    draw, small = ImageDraw.Draw(image), font(11)
    left, right, top, bottom = 72 * dpi, w - 16 * dpi, 10 * dpi, h - 34 * dpi
    line = np.where(np.isfinite(line), line, 0.0)
    scale = Scale(min(line.min(), 0.0), max(line.max(), 0.0), decades=decades)
    edges = np.asarray(edges, float)
    if log:                                             # energies may start at 0
        positive = edges[edges > 0]
        edges = np.log10(np.maximum(edges, positive[0] / 1e3 if edges[0] <= 0 else edges[0]))
    if right - left < 40 or bottom - top < 20:
        return image

    def x_of(at):
        return left + (at - edges[0]) / (edges[-1] - edges[0]) * (right - left)

    def y_of(value):
        return bottom - scale.fraction(np.asarray(value, float)) * (bottom - top)

    for tick in scale.ticks(5):
        y = float(y_of(tick))
        draw.line((left, y, right, y), "#e0e0e0")
        draw.text((left - 6, y), number_text(tick), "black", small, "rm")
    along = Scale(edges[0], edges[-1])
    fit = max(2, int((right - left) / (65 * dpi)))      # labels side by side
    marks = along.ticks(fit)
    if log:
        first, last = math.ceil(edges[0]), math.floor(edges[-1])
        marks = range(first, last + 1, max(1, math.ceil((last - first + 1) / fit)))
    for tick in marks:
        x = x_of(tick)
        draw.line((x, top, x, bottom), "#e0e0e0")
        draw.text((x, bottom + 5 * dpi), energy_text(10.0 ** tick) if log else number_text(tick), "black", small, "mt")
    draw.rectangle((left, top, right, bottom), outline="#808080")
    if here is not None:
        x = (x_of(edges[here]) + x_of(edges[here + 1])) / 2
        draw.line((x, top, x, bottom), "#4060ff")
    xs, ys = np.repeat(x_of(edges), 2)[1:-1], np.repeat(y_of(line), 2)
    draw.line(np.stack([xs, ys], 1).ravel().tolist(), "red", 2)
    draw.text(((left + right) / 2, h - 2), axis, "black", small, "mb")
    caption = Image.new("L", (h, round(16 * dpi)))
    ImageDraw.Draw(caption).text((h - (top + bottom) / 2, 8 * dpi), quantity, 255, small, "mm")
    image.paste("black", (0, 0), caption.rotate(90, expand=True))
    return image


# ---------------------------------------------------------------- 3D views

class Camera:
    def __init__(self):
        self.azimuth, self.elevation = -55.0, 30.0      # degrees
        self.zoom, self.dx, self.dy = 1.0, 0.0, 0.0     # shifts are fractions of the view size


class _Stage:
    """A box centred on the origin, seen in perspective: gives one ray per pixel and draws the frame."""

    def __init__(self, size, half, camera):
        self.size, self.half = size, np.asarray(half, float)
        a, e = math.radians(camera.azimuth), math.radians(camera.elevation)
        self.back = np.array([math.cos(e) * math.cos(a), math.cos(e) * math.sin(a), math.sin(e)])
        self.right = np.array([-math.sin(a), math.cos(a), 0.0])
        self.up = np.cross(self.back, self.right)
        radius = np.linalg.norm(self.half)
        self.eye = self.back * 3 * radius
        self.focal = camera.zoom * 0.4 * min(size) * math.sqrt(8)      # the whole box fits at zoom 1
        self.x, self.y = size[0] / 2 + camera.dx * min(size), size[1] / 2 + camera.dy * min(size)

    def rays(self, detail):
        """Directions (3, h, w) for one ray per `detail` x `detail` pixels."""
        w, h = (max(1, n // detail) for n in self.size)
        x = ((np.arange(w) + 0.5) * self.size[0] / w - self.x) / self.focal
        y = (self.y - (np.arange(h) + 0.5) * self.size[1] / h) / self.focal
        d = [r * x[None, :] + u * y[:, None] - b for r, u, b in zip(self.right, self.up, self.back)]
        d = np.array(d)
        d[d == 0] = 1e-12
        return d

    def cross(self, directions, low, high):
        """Distances at which the rays enter and leave a box, and the axis of the faces they use."""
        shape = (3,) + (1,) * (directions.ndim - 1)
        t1 = (np.reshape(low, shape) - self.eye.reshape(shape)) / directions
        t2 = (np.reshape(high, shape) - self.eye.reshape(shape)) / directions
        near, far = np.minimum(t1, t2), np.maximum(t1, t2)
        return near.max(0), far.min(0), near.argmax(0), far.argmin(0)

    def project(self, points):
        """Where points appear on the screen: NaN for those beside or behind the viewer."""
        p = np.asarray(points, float).reshape(-1, 3)
        depth = np.linalg.norm(self.eye) - p @ self.back
        depth[depth < 0.01] = np.nan
        return np.stack([self.x + self.focal * (p @ self.right) / depth,
                         self.y - self.focal * (p @ self.up) / depth], 1)

    def compose(self, rgb, opacity, labels):
        """Puts the ray cast picture inside the frame. `labels`: (name, low text, high text) per axis."""
        image = Image.new("RGB", self.size, "black")
        draw = ImageDraw.Draw(image)
        seen = [[s * self.eye[a] > self.half[a] for s in (-1, 1)] for a in range(3)]     # faces towards us
        front = []
        for axis in range(3):
            b, c = (axis + 1) % 3, (axis + 2) % 3
            for i in (0, 1):
                for j in (0, 1):
                    ends = np.zeros((2, 3))
                    ends[:, axis], ends[:, b], ends[:, c] = (-1, 1), 2 * i - 1, 2 * j - 1
                    line = self.project(ends * self.half).ravel().tolist()
                    if seen[b][i] or seen[c][j]:
                        front.append(line)
                    else:
                        draw.line(line, "#606030")
        rgb, opacity = (np.asarray(Image.fromarray(layer.clip(0, 255).astype(np.uint8)).resize(
            self.size, Image.BILINEAR), np.float32) for layer in (rgb, opacity * 255))
        behind = np.asarray(image) * (1 - opacity[..., None] / 255)
        image = Image.fromarray((behind + rgb).clip(0, 255).astype(np.uint8))
        draw = ImageDraw.Draw(image)
        for line in front:
            draw.line(line, "#a0a050")
        self._label(draw, labels)
        return image

    def _label(self, draw, labels):
        text = font(12)
        side = np.where(self.eye > 0, 1, -1)
        centre = self.project([0, 0, 0])[0]
        for axis, (name, low, high) in enumerate(labels):
            ends = np.array([side, side], float)        # on the box edges that face the viewer
            if axis < 2:
                ends[:, 2] = -1
            else:                                       # the upright edge furthest to the left
                corners = np.array([[x, y, -1] for x in (-1, 1) for y in (-1, 1)])
                ends[:] = corners[self.project(corners * self.half)[:, 0].argmin()]
            ends[:, axis] = -1, 1
            corners = self.project(ends * self.half)
            along = corners[1] - corners[0]
            out = np.array([-along[1], along[0]]) / (np.linalg.norm(along) + 1e-9)
            if out @ (corners.mean(0) - centre) < 0:    # labels go on the outside of their edge
                out = -out
            for corner, label, up in zip(corners, (low, high), (15, 7)):
                x, y = corner + out * dpi * (8 if axis == 2 else 17)
                y -= up * dpi if axis == 2 else 0       # above the labels of the other axes at its foot
                width = draw.textlength(label, text)
                x -= width * (0.5 - 0.5 * min(max(out[0] * 1.6, -1), 1))
                draw.text((min(max(x, 2), self.size[0] - width - 2), y), label, AXIS_COLORS[axis], text, "lm")
            # Small axes in the bottom left corner.
            x, y, right, up = 50 * dpi, self.size[1] - 55 * dpi, self.right[axis] * dpi, self.up[axis] * dpi
            draw.line((x, y, x + 34 * right, y - 34 * up), AXIS_COLORS[axis])
            draw.text((x + 46 * right, y - 46 * up), name, AXIS_COLORS[axis], text, "mm")


def _half(edges):
    size = np.array([e[-1] - e[0] for e in edges])
    return np.maximum(size / size.max(), 0.002) / 2     # a very thin mesh must stay visible, and wider than rounding


def _to_box(points, edges, half):
    """Mesh coordinates to the box's, which is centred on the origin."""
    low, high = (np.array([e[i] for e in edges]) for i in (0, -1))
    return ((np.asarray(points, float).reshape(-1, 3) - low) / (high - low) * 2 - 1) * half


def _axis_labels(names, edges):
    return [(name, number_text(e[0]), number_text(e[-1])) for name, e in zip(names, edges)]


def box_view(size, values, edges, scale, camera, cut, points=(), detail=1):
    """The outside of the mesh, minus the corner beyond the cell boundaries `cut` = (x, y, z):
    everything above x, below y and above z."""
    half = _half(edges)
    stage = _Stage(size, half, camera)
    d = stage.rays(detail)
    near, far, face, _ = stage.cross(d, -half, half)
    hit = far > near
    at = _to_box([e[c] for e, c in zip(edges, cut)], edges, half)[0]
    cut_near, cut_far, _, cut_face = stage.cross(d, (at[0], -half[1], at[2]), (half[0], at[1], half[2]))
    through = hit & (cut_far > cut_near) & (cut_near <= near + 1e-9)    # meets the missing corner first
    hit &= ~(through & (cut_far >= far - 1e-9))                         # and nothing behind it
    distance = np.where(through, cut_far, near) + 1e-7
    index = []
    for axis, e in enumerate(edges):
        where = ((stage.eye[axis] + d[axis] * distance) / half[axis] + 1) / 2 * (e[-1] - e[0]) + e[0]
        index.append((np.searchsorted(e, where, side="right") - 1).clip(0, len(e) - 2))
    rgb = scale.rgb(values[tuple(index)]).astype(float)
    rgb[~hit] = 0
    # Outline the faces, wherever neighbouring pixels are on different ones.
    side = np.where(hit, np.where(through, 3 + cut_face, face), -1)
    line = np.zeros(hit.shape, bool)
    line[:, 1:] |= side[:, 1:] != side[:, :-1]
    line[1:] |= side[1:] != side[:-1]
    rgb[line & hit] = 200
    image = stage.compose(rgb, hit.astype(float), _axis_labels("XYZ", edges))
    _scatter(image, stage, edges, half, points, scale)
    return image


def _scatter(image, stage, edges, half, points, scale):
    draw = ImageDraw.Draw(image)
    for x, y, z, value in points:
        _dot(draw, stage.project(_to_box((x, y, z), edges, half))[0], scale.rgb(value))


def iso_table(fractions, edges):
    """The mesh resampled on an even grid, linearly between cell centres, ready for iso_view."""
    table = np.nan_to_num(fractions, nan=-1.0)
    for axis, e in enumerate(edges):
        n = len(e) - 1
        m = min(max(2 * n, 32), 200)
        middle = (e[1:] + e[:-1]) / 2
        at = np.interp(e[0] + (np.arange(m) + 0.5) / m * (e[-1] - e[0]), middle, np.arange(n))
        low = at.astype(int)
        weight = (at - low).reshape([m if a == axis else 1 for a in range(3)])
        table = table.take(low, axis) * (1 - weight) + table.take(np.minimum(low + 1, n - 1), axis) * weight
    return table.astype(np.float32)


def iso_view(size, table, edges, scale, level, camera, points=(), detail=1, opacity=1.0):
    """The surface where the table reaches `level`; both are fractions of the colour scale."""
    half = _half(edges)
    stage = _Stage(size, half, camera)
    cells, flat = np.array(table.shape), table.ravel()
    stride = np.array([cells[1] * cells[2], cells[2], 1])
    light = stage.back + 0.5 * stage.up - 0.4 * stage.right
    light /= np.linalg.norm(light)
    shine = light + stage.back
    shine /= np.linalg.norm(shine)

    def inside(p):
        i = p.astype(np.int32)
        return flat.take((i[0] * cells[1] + i[1]) * cells[2] + i[2]) >= level

    def paint(a, b, entering, first):
        at = np.where(entering, b, a)
        i = at.astype(np.int32)
        normal = np.empty_like(at)
        for axis in range(3):                           # the surface faces the way the values fall
            ahead, behind = i.copy(), i.copy()
            ahead[axis] = np.minimum(i[axis] + 2, cells[axis] - 1)
            behind[axis] = np.maximum(i[axis] - 2, 0)
            normal[axis] = (flat[stride @ behind] - flat[stride @ ahead]) * cells[axis] / half[axis]
        if first:                                       # cut open by the side of the mesh
            place = at / cells[:, None] * 2 - 1
            face = np.abs(place).argmax(0)
            normal[:] = 0
            normal[face, np.arange(len(face))] = np.sign(place[face, np.arange(len(face))])
        normal /= np.linalg.norm(normal, axis=0) + 1e-12
        normal[:, stage.back @ normal < 0] *= -1        # seen from inside, through the front
        diffuse, gloss = (light @ normal).clip(0), (shine @ normal).clip(0) ** 40
        rgb = np.outer(0.25 + 0.75 * diffuse, (75, 75, 255)) + 160 * gloss[:, None]
        rim = 1 - (stage.back @ normal).clip(0, 1)      # rims stay more solid, like those of glass
        return rgb, (opacity + (1 - opacity) * 0.8 * rim ** 2).astype(np.float32)

    rgb, seen = _trace(stage, detail, cells, cells.max(), inside, paint)
    image = stage.compose(rgb, seen, _axis_labels("XYZ", edges))
    _scatter(image, stage, edges, half, points, scale)
    return image


def surface_view(size, cells, edges, names, scale, camera, style="SURFACE", opacity=1.0, grid=False,
                 points=(), detail=1):
    """The [u, v] cells as a landscape whose height is the value."""
    half = np.append(_half(edges), 0.17)
    stage = _Stage(size, half, camera)
    smooth = style == "SURFACE"
    heights = np.nan_to_num(np.maximum(scale.fraction(cells), 0.0015), nan=-1.0)      # a floor, even at zero
    bounds, owner = [], []
    for axis, e in enumerate(edges):
        n = len(e) - 1
        m = max(1024 // n, 1) * n                       # a whole number of table cells per mesh cell
        place = e[0] + (np.arange(m) + 0.5) / m * (e[-1] - e[0])
        cell = np.searchsorted(e, place, side="right") - 1
        owner.append(cell)
        bounds.append((e - e[0]) / (e[-1] - e[0]) * m)
        if smooth:
            at = np.interp(place, (e[1:] + e[:-1]) / 2, np.arange(n))
            low = at.astype(int)
            weight = (at - low).reshape((-1, 1) if axis == 0 else (1, -1))
            heights = heights.take(low, axis) * (1 - weight) + heights.take(np.minimum(low + 1, n - 1), axis) * weight
        else:
            heights = heights.take(cell, axis)
    mu, mv = heights.shape
    flat = heights.astype(np.float32).ravel()
    if smooth:
        slope_u, slope_v = np.gradient(heights, 2 * half[0] / mu, 2 * half[1] / mv)
        bright = 0.35 + 0.65 * np.abs(0.35 * slope_u * 0.34 + 0.3 * slope_v * 0.34 + 0.88) / np.sqrt(
            (slope_u * 0.34) ** 2 + (slope_v * 0.34) ** 2 + 1)
        bright = bright.astype(np.float32).ravel()

    def inside(p):
        return p[2] < flat.take(p[0].astype(np.int32) * mv + p[1].astype(np.int32))

    def paint(a, b, entering, first):
        at = np.where(entering, b, a)
        i, j = at[0].astype(np.int32), at[1].astype(np.int32)
        level, seen = at[2], np.full(len(i), opacity, np.float32)
        side = first & (level < 0.999)                  # entered through a side of the box, not its top
        if smooth:
            shade, top = bright.take(i * mv + j), np.ones(len(i), bool)
            seen[side] = 0                              # looking under the surface
        else:
            u, v = owner[0][i], owner[1][j]
            other = np.where(entering, a, b)
            wall_u = u != owner[0][other[0].astype(np.int32)]
            wall_v = v != owner[1][other[1].astype(np.int32)]
            top = ~(wall_u | wall_v | side)
            level = np.where(top, flat.take(i * mv + j), level)
            shade = np.where(top, 1.0, np.where(wall_v, 0.65, 0.8))
            if style == "FLYING_SURFACE":
                seen[~top] = 0
        rgb = scale.colors[(level.clip(0, 1) * 255).round().astype(np.uint8)] * shade[:, None]
        if grid:
            for t, edge, cell in zip(at, bounds, (owner[0][i], owner[1][j])):
                near = np.minimum(t - edge[cell], edge[cell + 1] - t) / (edge[cell + 1] - edge[cell])
                rgb[top & (near < 0.05)] *= 0.35
        return rgb, seen

    count = int(np.clip(2 * max(cells.shape), 128, 600))
    rgb, seen = _trace(stage, detail, np.array([mu, mv, 1]), count, inside, paint)
    labels = _axis_labels(names, edges) + [("val", number_text(scale.low), number_text(scale.high))]
    image = stage.compose(rgb, seen, labels)
    if len(points):
        draw = ImageDraw.Draw(image)
        for u, v, value in points:
            at = _to_box((u, v, scale.fraction(np.float64(value))), [*edges, (0.0, 1.0)], half)
            _dot(draw, stage.project(at)[0], scale.rgb(value))
    return image


def _trace(stage, detail, cells, count, inside, paint):
    """Walks along every ray in `count` steps and blends paint() wherever inside() changes.

    Both work in table cells, `cells` being the size of the table along each axis.
    paint(before, after, entering, first) returns the colours and the opacities.
    """
    d = stage.rays(detail)
    shape = d.shape[1:]
    d = d.reshape(3, -1)
    near, far, _, _ = stage.cross(d, -stage.half, stage.half)
    rays = np.flatnonzero(far > near)
    near, far, d = near[rays], far[rays], d[:, rays]
    # To table cells, keeping clear of the ends so that rounding cannot leave the table.
    margin = np.where(cells > 1, 0.02 + 4e-5 * cells, 0.0)
    factor, shift = (cells - 2 * margin) / (2 * stage.half), stage.half
    p = ((stage.eye[:, None] + d * near + shift[:, None]) * factor[:, None] + margin[:, None]).astype(np.float32)
    step = (d * (far - near) / count * factor[:, None]).astype(np.float32)

    colors, clear = np.zeros((shape[0] * shape[1], 3), np.float32), np.ones(shape[0] * shape[1], np.float32)
    was = np.zeros(len(rays), bool)
    for i in range(count + 1):
        now = inside(p)
        hit = np.flatnonzero(now != was)
        if len(hit):
            side = now[hit]
            b = p[:, hit]
            a = b - step[:, hit] if i else b
            for _ in range(7):                          # close in on the crossing
                middle = (a + b) / 2
                past = inside(middle) == side
                a, b = np.where(past, a, middle), np.where(past, middle, b)
            rgb, opacity = paint(a, b, side, i == 0)
            ray = rays[hit]
            colors[ray] += rgb * (clear[ray] * opacity)[:, None]
            clear[ray] *= 1 - opacity
            was[hit] = side
            left = clear[rays] > 0.02
            if left.mean() < 0.85:                      # drop the rays that have ended
                rays, was, p, step = rays[left], was[left], p[:, left], step[:, left]
        p += step
    return colors.reshape(*shape, 3), 1 - clear.reshape(shape)
