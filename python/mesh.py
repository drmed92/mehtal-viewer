"""Reads mesh tallies: MCNP FMESH files (meshtal), MCNPX/MCNP6 TMESH tallies
(text mctal file) and Serpent Cartesian detectors (_det0.m)."""
import gzip
import io
import os
import re
import zipfile
from functools import partial

import numpy as np

# Tally numbers that the NEA viewer names (the convention of its IDAT database).
IDAT_NAMES = {4: "Flux", 14: "Capture", 24: "Fission", 34: "Elastic Scattering"}
TOTAL = "Total"
DAMAGED = "The file is damaged or incomplete: some mesh values are missing."
OPERATIONS = ("A", "B", "A - B", "A / B", "(A - B) / B", "A + B", "A * B")
HEAD = re.compile(r" *Mesh Tally Number +(\d+).*\n")


class Unreadable(ValueError):
    """What is wrong with a file or a tally, in words for the user."""


class Mesh:
    """One mesh tally. The numbers are only read by load(), when the tally is first shown.

    edges:  the cell boundaries along X, Y and Z
    groups: the energy bins, each a (low, high) pair in MeV or a text label such as "Total"
    values, errors: [group, x, y, z] arrays, the errors being relative
    """

    def __init__(self, name, info, read):
        self.name, self.info, self._read = name[:250], info[:250], read

    def load(self):
        if self._read:
            try:
                edges, groups, values, errors = self._read()
            except (Unreadable, MemoryError):
                raise
            except Exception as error:                  # whatever the reader stumbled over
                raise Unreadable(DAMAGED) from error
            if not all(map(possible, edges)):
                raise Unreadable("This mesh has impossible cell edges.")
            self.edges, self.groups, self.values, self.errors = edges, groups, _usable(values), _usable(errors)
            self._read = None
        return self


def possible(edges):
    """Whether edges can bound cells: rising, finite, and not lost in rounding far from the origin."""
    if len(edges) < 2 or not (np.abs(edges) < 1e100).all() or (np.diff(edges) < 0).any():
        return False
    return edges[-1] - edges[0] > max(1e-100, 1e-9 * np.abs(edges).max())


def _usable(values):
    """The values, with NaN (an empty cell) for Infinity and others that no scale can hold."""
    bad = ~(np.abs(values) < 1e150)
    return np.where(bad, np.nan, values) if bad.any() else values


def text_size(path):
    """How many bytes a file has once unpacked."""
    size = os.path.getsize(path)
    with open(path, "rb") as f:
        start = f.read(2)
        if start == b"\x1f\x8b" and size > 18:
            f.seek(-4, os.SEEK_END)                     # gzip ends with it, but only modulo 4 GB
            unpacked = int.from_bytes(f.read(4), "little")
            return unpacked if size < unpacked < 1100 * size else size
    if start == b"PK":
        with zipfile.ZipFile(path) as z:
            return sum(entry.file_size for entry in z.infolist())
    return size


def open_file(path):
    """Returns (title, meshes) for any supported file, zipped or not."""
    with open(path, "rb") as f:
        data = f.read()
    if data[:2] == b"\x1f\x8b":
        data = gzip.decompress(data)
    elif data[:2] == b"PK":
        with zipfile.ZipFile(io.BytesIO(data)) as z:
            names = [n for n in z.namelist() if not n.endswith("/")]
            if len(names) != 1:
                raise Unreadable(f"The ZIP must contain a single file, this one has {len(names)}.")
            data = z.read(names[0])
    start = data[:65536]
    if sum(start.count(c) for c in range(32) if c not in b"\t\n\v\f\r") > len(start) / 50:
        raise Unreadable("This is not a text file, so it cannot be a mesh tally.")
    text = data.decode("latin-1").replace("\r\n", "\n")

    title, meshes = _open_meshtal(text)
    if not meshes and re.search(r"^ntal", text[:65536], re.M):
        title, meshes = _open_mctal(text)
    if not meshes and "DET" in text:
        meshes = _open_serpent(text)
    if not meshes:
        raise Unreadable("There is no Cartesian mesh tally in this file. "
                         "Supported: MCNP meshtal and mctal files, Serpent _det0.m files.")
    return title[:250] or os.path.basename(path), meshes


# ---------------------------------------------------------------- numbers

def _separate(text):
    """Undoes three Fortran habits: columns printed with no space before a minus sign (73.000-1.5E-05),
    three-digit exponents without the E (1.5-104) and asterisks for numbers too wide for their column."""
    text = re.sub(r"(?<=[\d.])-(?=\d+\.)", " -", re.sub(r"\*+", " nan ", text))
    return re.sub(r"(?<=[\d.])([+-]\d{3})(?!\d)", r"E\1", text)


def _numbers(text, count):
    """The first `count` numbers of the text."""
    for attempt in (str, _separate):
        found = attempt(text).split(None, count)[:count]
        if len(found) == count:
            try:
                return np.array(found, float)
            except ValueError:
                pass
    raise Unreadable(DAMAGED)


def _pairs(edges):
    return list(zip(edges[:-1], edges[1:]))


# ---------------------------------------------------------------- MCNP FMESH

def _open_meshtal(text):
    heads, at = [], text.find("Mesh Tally Number")      # ten times faster than a regular expression
    while at >= 0:
        head = HEAD.match(text, text.rfind("\n", 0, at) + 1)
        heads += [head] if head else []
        at = text.find("Mesh Tally Number", at + 1)
    if not heads:
        return "", []
    title = re.search(r"^(.*)\n.*Number of histories", text[:heads[0].start()], re.M)
    meshes = []
    for head, end in zip(heads, [h.start() for h in heads[1:]] + [len(text)]):
        start = text.find("Tally bin boundaries:", head.end(), end)
        info = [line.strip() for line in text[head.end():max(start, head.end())].splitlines() if line.strip()]
        comment = [line for line in info if "mesh tally" not in line and "user bin" not in line]
        number = int(head[1])
        label = comment[0] if comment else IDAT_NAMES.get(number, "")
        name = f"Mesh Tally Number {number:>4}" + (f" - {label}" if label else "")
        info = " ".join(line for line in info if line not in comment)
        meshes.append(Mesh(name, info, partial(_read_fmesh, text, start, end)))
    return title[1].strip() if title else "", meshes


def _read_fmesh(text, start, end):
    if start < 0:
        raise Unreadable("This tally has no bin boundaries.")
    # Bin boundaries, one "name: numbers" line each, up to a blank line.
    edges, energies, times = {}, [], []
    start = text.index("\n", start) + 1
    while True:
        stop = text.index("\n", start)
        line, start = text[start:stop], stop + 1
        if not line.strip():
            break
        key, _, rest = line.rpartition(":")
        if "direction" in key:
            edges[key.split()[0]] = _even(np.array(rest.split(), float))
        elif "Energy bin boundaries" in key:
            energies = [float(v) for v in rest.split()]
        elif "Time bin boundaries" in key:
            times = [float(v) for v in rest.split()]
    if list(edges) != ["X", "Y", "Z"]:
        raise Unreadable("Cylindrical mesh: only Cartesian meshes (GEOM=xyz) are supported." if "R" in edges else DAMAGED)
    edges = list(edges.values())
    shape = tuple(len(e) - 1 for e in edges)

    body = text[start:end]
    header = re.search(r"Rel Error(.*)\n", body)
    if header:
        values, errors = _read_columns(body[header.end():], shape, "Volume" in header[1])
    else:
        values, errors = _read_matrices(body, shape)
    return edges, _group_names(energies, times, len(values)), values, errors


def _even(edges):
    """MCNP rounds the edges to 2 decimals: gives evenly spaced ones their exact values back."""
    if not possible(edges):
        return edges
    exact = np.linspace(edges[0], edges[-1], len(edges))
    return exact if np.abs(edges - exact).max() < 0.0101 else edges


def _read_columns(body, shape, with_volume):
    """OUT=col and cf: one row per cell, energy varying slowest and Z fastest."""
    columns = (-4, -3) if with_volume else (-2, -1)
    rows_only = re.compile(r"([ \t]*(Total[ \t]+)*[-.\d*].*\n?)*")       # another file or a note may follow them
    for attempt in (str, _separate, lambda text: _separate(rows_only.match(text)[0])):
        try:
            rows = np.loadtxt(io.StringIO(attempt(body)), usecols=columns, ndmin=2)
        except ValueError:
            continue
        if len(rows) and len(rows) % np.prod(shape) == 0:
            return rows[:, 0].reshape(-1, *shape), rows[:, 1].reshape(-1, *shape)
    raise Unreadable(DAMAGED)


def _read_matrices(body, shape):
    """OUT=ij, ik and jk: a table of values then one of errors for each layer and energy."""
    tables = list(re.finditer(r"Tally Results: +([XYZ]) \(across\) by ([XYZ]) \(down\)", body))
    if not tables:
        raise Unreadable("This tally has no values.")
    across, down = "XYZ".index(tables[0][1]), "XYZ".index(tables[0][2])
    layer = 3 - across - down
    if len(tables) % shape[layer]:
        raise Unreadable(DAMAGED)

    def table(start, end):
        # A line of column centres, then rows made of the row centre and its values.
        found = _numbers(body[start:end], shape[across] + shape[down] * (shape[across] + 1))
        return found[shape[across]:].reshape(shape[down], -1)[:, 1:]

    values, errors = [], []
    for this, end in zip(tables, [t.start() for t in tables[1:]] + [len(body)]):
        middle = body.index("Relative Errors", this.end())
        values.append(table(this.end(), middle))
        errors.append(table(middle + len("Relative Errors"), end))
    order = [1 + [layer, down, across].index(axis) for axis in range(3)]
    stacked = (-1, shape[layer], shape[down], shape[across])
    return tuple(np.array(a).reshape(stacked).transpose(0, *order) for a in (values, errors))


def _group_names(energies, times, count):
    names = _pairs(energies)
    if len(names) > 1:
        names.append(TOTAL)
    if times:
        spans = [f"{number_text(low)} to {number_text(high)} shakes" for low, high in _pairs(times)]
        if len(spans) > 1:
            spans.append("all times")
        names = [f"{group_text(energy)}, {span}" for energy in names for span in spans]
    # Anything else, such as D1SUNED's nuclide bins, is just numbered.
    return names if len(names) == count else [f"Bin {i + 1}" for i in range(count)]


# ---------------------------------------------------------------- MCNPX TMESH

def _open_mctal(text):
    meshes = []
    for block in re.split(r"^(?=tally )", text, flags=re.M)[1:]:
        head = block.split("\n", 1)[0].split()
        if len(head) > 3 and int(head[3]) < 0:      # a negative type marks a mesh tally
            meshes.append(Mesh(f"Mesh Tally Number {head[1]:>4}", "TMESH mesh tally.",
                               partial(_read_tmesh, block, int(head[3]))))
    return text.split("\n", 2)[1].strip(), meshes


def _read_tmesh(block, kind):
    if kind != -1:
        raise Unreadable("Cylindrical or spherical mesh: only Cartesian meshes (RMESH) are supported.")
    cells = re.search(r"^f +\d+ +\d+ +(\d+) +(\d+) +(\d+).*\n", block, re.M)
    shape = tuple(int(n) for n in cells.groups())
    after = block.index("\nd ", cells.end())
    bounds = _numbers(block[cells.end():after], sum(shape) + 3)
    edges = np.split(bounds, np.cumsum([n + 1 for n in shape])[:2])
    start = block.index("\nvals", after) + 5
    if any(int(n) > 1 for n in re.findall(r"^[dusmcet][tc]? +(\d+)", block[after:start], re.M)):
        raise Unreadable("RMESH tallies with several keywords are not supported: use one keyword per RMESH card.")
    found = _numbers(block[start:], 2 * int(np.prod(shape))).reshape(*shape[::-1], 2)
    values, errors = (found[..., i].transpose()[None] for i in (0, 1))
    return edges, ["All energies"], values, errors


# ---------------------------------------------------------------- Serpent

def _open_serpent(text):
    arrays = {name: body for name, body in re.findall(r"^[ \t]*DET(\w+)[ \t]*=[ \t]*\[([^\]]*)\]", text, re.M)}
    meshes = []
    for name in arrays:
        if all(name + axis in arrays for axis in "XYZ"):
            try:
                meshes += _read_detector(arrays, name)
            except (ValueError, IndexError) as error:
                raise Unreadable(f"Detector {name} is damaged or incomplete: some mesh values are missing.") from error
    return meshes


def _read_detector(arrays, name):
    def rows(key):
        return np.loadtxt(io.StringIO(arrays[key]), ndmin=2)

    edges = [np.append(r[:, 0], r[-1, 1]) for r in (rows(name + axis) for axis in "XYZ")]
    shape = [len(e) - 1 for e in edges]
    groups = [(r[0], r[1]) for r in rows(name + "E")] if name + "E" in arrays else [(1e-11, 20.0)]
    found = rows(name)[:, 10:12]                    # after ten bin numbers: the value and its error
    bins, rest = divmod(len(found), len(groups) * np.prod(shape))
    if rest or not bins:
        raise ValueError
    # Energy varies slowest, then the reaction, material or cell bins, then Z, Y and X.
    found = found.reshape(len(groups), bins, *shape[::-1], 2).transpose(5, 1, 0, 4, 3, 2)
    return [_result(f"DET {name}" + (f" - bin {i + 1}" if bins > 1 else ""), "Serpent detector.",
                    edges, groups, *found[:, i]) for i in range(bins)]


# ---------------------------------------------------------------- transforms and A/B operations

def transform(mesh, factors):
    """Applies x' = a x + b to the axes "X", "Y", "Z", "Energy" and to "Value"."""
    if all(ab == (1.0, 0.0) for ab in factors.values()):
        return mesh
    edges, values, errors = [], mesh.values, mesh.errors
    for i, axis in enumerate("XYZ"):
        a, b = factors[axis]
        moved = a * mesh.edges[i] + b
        if a < 0:
            moved, values, errors = moved[::-1], np.flip(values, i + 1), np.flip(errors, i + 1)
        edges.append(moved)
    a, b = factors["Energy"]
    groups = [g if isinstance(g, str) else tuple(sorted((a * g[0] + b, a * g[1] + b))) for g in mesh.groups]
    a, b = factors["Value"]
    moved = a * values + b
    errors = _relative(np.abs(a * values) * errors, moved)
    return _result(mesh.name, mesh.info, edges, groups, moved, errors)


def combine(a, b, operation):
    """One of OPERATIONS on two tallies, on the mesh of A. B is read at the centres of A's
    cells, so the meshes may differ; cells of A outside B are left empty (NaN)."""
    if operation in "AB":
        return a if operation == "A" else b
    if len(a.values) != len(b.values):
        raise Unreadable(f"A has {len(a.values)} energy bins and B has {len(b.values)}: they cannot be combined.")
    where, outside = [], []
    for ours, theirs in zip(a.edges, b.edges):
        at = np.searchsorted(theirs, (ours[:-1] + ours[1:]) / 2, side="right") - 1
        outside.append((at < 0) | (at >= len(theirs) - 1))
        where.append(at.clip(0, len(theirs) - 2))
    v1, e1 = a.values, a.errors
    v2, e2 = (array[np.ix_(range(len(array)), *where)] for array in (b.values, b.errors))
    for axis, out in enumerate(outside):
        v2[(slice(None),) * (axis + 1) + (out,)] = np.nan
    with np.errstate(divide="ignore", invalid="ignore"):
        if operation in ("A - B", "A + B"):
            values = v1 - v2 if operation == "A - B" else v1 + v2
            errors = _relative(np.hypot(v1 * e1, v2 * e2), values)
        elif operation == "A * B":
            values, errors = v1 * v2, np.hypot(e1, e2)
        else:
            ratio = v1 / v2
            ratio[~np.isfinite(ratio)] = np.nan
            values = ratio - 1 if operation == "(A - B) / B" else ratio
            errors = _relative(np.abs(ratio) * np.hypot(e1, e2), values)
    return _result(f"{operation}   A: {a.name}   B: {b.name}", a.info, a.edges, a.groups, values, errors)


def _relative(error, value):
    with np.errstate(divide="ignore", invalid="ignore"):
        return np.where(value == 0, 0.0, error / np.abs(value))


def _result(name, info, *data):
    return Mesh(name, info, lambda: data).load()


# ---------------------------------------------------------------- text

def number_text(value):
    """1.67061E-6, 0.625, 20.0: the way the NEA viewer writes numbers."""
    mantissa, _, exponent = f"{value:.6g}".partition("e")
    if "." not in mantissa and mantissa[-1].isdigit():
        mantissa += ".0"
    return f"{mantissa}E{int(exponent)}" if exponent else mantissa


def energy_text(mev):
    for factor, unit in ((1, "MeV"), (1e3, "keV")):
        if mev * factor >= 1:
            return f"{number_text(mev * factor)} {unit}"
    return f"{number_text(mev * 1e6)} eV"


def group_text(group):
    return group if isinstance(group, str) else f"{energy_text(group[0])} - {energy_text(group[1])}"
