"""Checks the reader on files whose contents are known, and the geometry of the pictures.

Run with: python test_viewer.py
"""
import gzip
import os
import sys
import tempfile
import zipfile

import numpy as np

import mesh
import render

SAMPLES = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "samples")
sys.path.insert(0, SAMPLES)
from make_samples import EDGES, expected  # noqa: E402

FORMATS = os.path.join(SAMPLES, "formats")
BLUE, RED = render.COLORMAPS["RAINBOW"][[0, 255]]


def made(values, edges=None, errors=None):
    """A mesh with one energy bin, one cell per unit of length."""
    edges = edges or [np.arange(n + 1.0) for n in values.shape]
    return mesh._result("", "", edges, ["Total"], values[None], (np.zeros(values.shape) if errors is None else errors)[None])


def fails(action, *args):
    try:
        action(*args)
    except ValueError:
        return True
    return False


def test_formats():
    names = os.listdir(FORMATS)
    assert len(names) == 9
    for name in names:
        _, (tally,) = mesh.open_file(os.path.join(FORMATS, name))
        tally.load()
        values, errors = expected(len(tally.groups))
        assert np.allclose(tally.values, values, rtol=1e-12, atol=0), name
        assert np.allclose(tally.errors, errors, rtol=0, atol=6e-5), name
        assert all(np.allclose(e, known) for e, known in zip(tally.edges, EDGES)), name
    _, (tally,) = mesh.open_file(os.path.join(FORMATS, "fmesh_ij"))
    assert [mesh.group_text(g) for g in tally.load().groups] == [
        "0.0 eV - 0.625 eV", "0.625 eV - 100.0 keV", "100.0 keV - 20.0 MeV", "Total"]


def test_compressed_and_damaged():
    with open(os.path.join(FORMATS, "fmesh_ij"), "rb") as f:
        data = f.read()
    with tempfile.TemporaryDirectory() as folder:
        path = os.path.join(folder, "file")

        def values(content):
            with open(path, "wb") as f:
                f.write(content)
            return mesh.open_file(path)[1][0].load().values

        reference = values(data)
        assert np.array_equal(values(gzip.compress(data)), reference) and mesh.text_size(path) == len(data)
        assert np.array_equal(values(data.replace(b"\n", b"\r\n")), reference)
        assert np.array_equal(values(b"".join(line for line in data.splitlines(True) if b"in: " not in line)), reference)
        with zipfile.ZipFile(path + ".zip", "w") as z:
            z.writestr("meshtal", data)
        with open(path + ".zip", "rb") as f:
            assert np.array_equal(values(f.read()), reference) and mesh.text_size(path) == len(data)
        assert fails(values, b"nothing to see here") and mesh.text_size(path) == 19
        assert fails(values, bytes(1000) + data)        # not a text file
        for name in os.listdir(FORMATS):
            with open(os.path.join(FORMATS, name), "rb") as f:
                whole = f.read()
            assert np.array_equal(values(whole + b"\n A note 1 2 3\n"), values(whole)), f"note after {name}"
            if name.startswith("fmesh"):                # two files in one
                assert np.array_equal(values(whole + whole), values(whole)), f"{name} twice"
            for part in (0.5, 0.7, 0.95):
                assert fails(values, whole[:int(part * len(whole))]), f"accepted {part} of {name}"
        with open(os.path.join(FORMATS, "serpent_det0.m"), "rb") as f:
            assert fails(values, f.read()[:-20])        # the last edge would be 3.0, cut from 3.00000E+01


def test_odd_numbers():
    """A value that is no number gives an empty cell; an impossible edge has the tally refused."""
    with open(os.path.join(FORMATS, "fmesh_col")) as f:
        text = f.read()

    def read(old, new):
        assert text.count(old) == 1, old
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "file")
            with open(path, "w") as f:
                f.write(text.replace(old, new))
            return mesh.open_file(path)[1][0].load()

    known = expected(4)[0]
    for word in ("NaN", "Infinity", "-Infinity", "************"):
        values = read("-2.00000E-06 1.10000E-02", f" {word} 1.10000E-02").values
        assert np.isnan(values[0, 0, 0, 1]), word
        values[0, 0, 0, 1] = known[0, 0, 0, 1]
        assert np.allclose(values, known, rtol=1e-12, atol=0), word
    for edges in ("1.5 0.5 -0.5 -1.5", "1 1 1 1", "-1.5 NaN 0.5 1.5", "-1.5 ******** 0.5 1.5", "-1.5 -0.5 one 1.5", "-1E+308 0 0.5 1E+308", "0 1E-310 2E-310 3E-310"):
        assert fails(read, "-1.50     -0.50      0.50      1.50", edges), edges


def test_transform_and_combine():
    values, errors = expected(1)
    a = mesh._result("", "", [np.array(e) for e in EDGES], ["Total"], values, errors)
    factors = {axis: (1.0, 0.0) for axis in ("X", "Y", "Z", "Energy", "Value")}
    moved = mesh.transform(a, {**factors, "Y": (-2.0, 1.0), "Value": (10.0, 0.0)})
    assert moved.edges[1].tolist() == [-15, -13, -7, -3, 1]
    assert np.allclose(moved.values, 10 * values[:, :, ::-1]) and np.allclose(moved.errors, errors[:, :, ::-1])

    a = made(np.full((4, 1, 1), 6.0), errors=np.full((4, 1, 1), 0.3))
    b = made(np.array([2.0, 3.0]).reshape(2, 1, 1), [np.array([0.0, 2, 3]), *a.edges[1:]], np.full((2, 1, 1), 0.4))
    ratio = mesh.combine(a, b, "A / B")                 # other cells, and the last one of A is outside B
    assert ratio.values.ravel()[:3].tolist() == [3, 3, 2] and np.isnan(ratio.values.ravel()[3])
    assert np.allclose(ratio.errors.ravel()[:3], 0.5)
    difference = mesh.combine(a, b, "A - B")
    assert np.allclose(difference.errors.ravel()[0], np.hypot(6 * 0.3, 2 * 0.4) / 4)
    assert np.allclose(mesh.combine(a, b, "(A - B) / B").values.ravel()[:3], [2, 2, 1])


def test_scale():
    scale = render.Scale(0, 100, decades=2)
    assert scale.fraction(np.array([0.5, 1, 10, 100, 1e3])).tolist() == [0, 0, 0.5, 1, 1]
    assert np.isclose(scale.value(0.5), 10) and np.allclose(scale.ticks(), [1, 2, 5, 10, 20, 50, 100])
    assert render.Scale(-1, 4, "RED_BLUE").fraction(np.array([-4.0, 0, 4])).tolist() == [0, 0.5, 1]
    assert np.allclose(render.Scale(0, 1.67061e-6).ticks(), np.arange(17) * 1e-7)
    assert render.Scale(0, 0).rgb([0, np.nan]).tolist() == [BLUE.tolist(), list(render.EMPTY)]
    assert [mesh.number_text(v) for v in (1.67061e-6, 0, 100, 0.625, 1e36)] == ["1.67061E-6", "0.0", "100.0", "0.625", "1.0E36"]


def test_slice_orientation():
    cells = np.zeros((4, 2))
    cells[3, 1] = 1                                     # right, top
    edges = [np.arange(5.0), np.arange(3.0)]
    frame = render.Frame((400, 200), edges)
    picture = np.asarray(render.slice_view(cells, edges, render.Scale(0, 1), frame))
    assert picture[50, 350].tolist() == RED.tolist() and picture[150, 350].tolist() == BLUE.tolist()
    assert frame.to_screen(*frame.to_mesh(10, 20)) == (10, 20)


def test_views_from_above():
    """Seen from straight above, X runs down the screen and Y to the right."""
    camera = render.Camera()
    camera.azimuth, camera.elevation = 0.0, 90.0
    values = np.zeros((3, 3, 3))
    values[2, 0, 2] = values[1, 1, 1] = 1               # one corner on top, and the very centre
    edges, scale = [np.arange(4.0)] * 3, render.Scale(0, 1)

    def pixel(cut, x, y):
        return np.asarray(render.box_view((300, 300), values, edges, scale, camera, cut))[y, x].tolist()

    uncut = (3, 0, 3)
    assert pixel(uncut, 150, 150) == BLUE.tolist()
    assert pixel(uncut, 80, 220) == RED.tolist() and pixel(uncut, 220, 80) == BLUE.tolist()
    assert pixel((0, 3, 2), 150, 150) == RED.tolist()   # the top layer removed shows the centre
    for style in ("LEGO_PLOT", "FLYING_SURFACE"):
        picture = render.surface_view((300, 300), values[:, :, 2], edges[:2], "XY", scale, camera, style)
        assert picture.getpixel((80, 220)) == tuple(RED) and picture.getpixel((150, 150)) == tuple(BLUE), style


def test_iso_surface_is_a_ball():
    centres = (np.arange(40) + 0.5) / 40 - 0.5
    x, y, z = np.meshgrid(centres, centres, centres, indexing="ij")
    edges, scale = [np.linspace(-0.5, 0.5, 41)] * 3, render.Scale(0, 1)
    table = render.iso_table(1 - np.sqrt(x * x + y * y + z * z), edges)
    size, camera, radius = (400, 400), render.Camera(), 0.3
    stage = render._Stage(size, [0.5] * 3, camera)
    picture = np.asarray(render.iso_view(size, table, edges, scale, 1 - radius, camera))
    ball = (picture[..., 2] > 60) & (picture[..., 0].astype(int) * 1.5 < picture[..., 2])
    distance = np.linalg.norm(stage.eye)
    seen = np.pi * (stage.focal * radius) ** 2 / (distance ** 2 - radius ** 2)
    assert abs(ball.sum() / seen - 1) < 0.03, ball.sum() / seen


def test_transparency():
    """Through a half transparent surface, the one inside of it shows."""
    centres = (np.arange(40) + 0.5) / 40 - 0.5
    x, y, z = np.meshgrid(centres, centres, centres, indexing="ij")
    r, edges, scale = np.sqrt(x * x + y * y + z * z), [np.linspace(-0.5, 0.5, 41)] * 3, render.Scale(0, 1)
    shell = np.exp(-((r - 0.4) / 0.05) ** 2)
    for opacity in (1, 0.5):
        hollow, filled = (np.asarray(render.iso_view((200, 200), render.iso_table(values, edges), edges, scale, 0.5,
                                                     render.Camera(), opacity=opacity)) for values in (shell, np.where(r < 0.2, 1, shell)))
        assert np.array_equal(hollow, filled) == (opacity == 1)


def test_extremes():
    """Whatever is typed, turned or measured, the views can still be drawn."""
    for low, high in ((-np.inf, np.inf), (0, np.inf), (1e308, 1.7e308), (1e-320, 1e-310), (1e20, 1.0000000000000002e20), (0, 1e-300)):
        for decades in (None, 2, 30, np.inf):
            for colormap in ("RAINBOW", "RED_BLUE"):
                scale = render.Scale(low, high, colormap, decades)
                assert len(scale.ticks()) < 1000 and 0 <= scale.fraction(np.float64(1)) <= 1, (low, high, decades)
    size, scale, camera = (90, 80), render.Scale(0, 1), render.Camera()
    values = np.random.default_rng(1).random((5, 6, 7))
    points = [(0.5, 0.5, 0.5, 1), (1e100, -1e100, 1e100, 1)]
    for thin in (1e-3, 1e-6, 1e-12):
        for axis in range(3):
            edges = [np.linspace(0, thin if a == axis else 1, n + 1) for a, n in enumerate(values.shape)]
            for turn, camera.zoom in enumerate((0.05, 1, 50)):
                camera.azimuth, camera.elevation = 40 + 100 * turn, 89 * (turn - 1)
                render.box_view(size, values, edges, scale, camera, (2, 3, 3), points)
                render.iso_view(size, render.iso_table(values, edges), edges, scale, 0.5, camera, points)
                render.surface_view(size, values[0], edges[1:], "YZ", scale, camera, points=[p[1:] for p in points])
                render.slice_view(values[0], edges[1:], scale, render.Frame(size, edges[1:]), points=[p[1:] for p in points])


if __name__ == "__main__":
    for name, test in list(globals().items()):
        if name.startswith("test_"):
            test()
            print("ok", name)
