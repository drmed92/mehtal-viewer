"""Writes the sample files, in the exact layouts of MCNP and Serpent.

demo_core.meshtal.gz  an invented reactor core, to try the viewers with
formats/              one tiny mesh in every supported format, for the tests: see expected()
"""
import gzip
import os

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))


def number(value):
    """Fortran's 1PE12.5, which drops the E when the exponent has three digits."""
    mantissa, exponent = f"{value:.5E}".split("E")
    text = f"{mantissa}E{int(exponent):+03d}" if abs(int(exponent)) < 100 else f"{mantissa}{int(exponent):+04d}"
    return text.rjust(12)


def head(title):
    return (f"mcnp   version 6     ld=02/20/18  probid =  12/24/26 12:00:00 \n {title}\n"
            " Number of histories used for normalizing tallies =       1000000.00\n")


def fmesh(tally, edges, energies, values, errors, out, times=None):
    """One tally. values and errors are [energy, time, x, y, z], totals included."""
    text = [f"\n Mesh Tally Number{tally:10d}\n This is a neutron mesh tally.\n\n Tally bin boundaries:\n"]
    for axis, e in zip("XYZ", edges):
        text.append(f"    {axis} direction:" + "".join(f"{v:10.2f}" for v in e) + "\n")
    if times:
        text.append("    Time bin boundaries:" + "".join(f"{v:9.2E}".rjust(10) for v in times) + "\n")
    text.append("    Energy bin boundaries:" + "".join(f"{v:9.2E}" for v in energies) + "\n\n")
    middles = [(np.array(e[1:]) + np.array(e[:-1])) / 2 for e in edges]
    ne, nt = values.shape[:2]
    e_names = [f"{e:11.3E}" for e in energies[1:]] + ["   Total   "]
    t_names = [f"{t:11.3E}" for t in times[1:]] + ["   Total   "] if times else [""]
    if out in ("col", "cf"):
        text.append(("   Energy  " if ne > 1 else "  ") + ("    Time   " if times else "")
                    + "      X         Y         Z     Result     Rel Error"
                    + ("     Volume    Rslt * Vol" if out == "cf" else "") + "\n")
        for (e, t, *cell), value in np.ndenumerate(values):
            row = (e_names[e] if ne > 1 else "  ") + t_names[t]
            row += "".join(f"{m[c]:10.3f}" for m, c in zip(middles, cell))
            row += number(value) + number(errors[(e, t, *cell)])
            if out == "cf":
                volume = np.prod([edge[c + 1] - edge[c] for edge, c in zip(edges, cell)])
                row += number(volume) + number(volume * value)
            text.append(row + "\n")
        return "".join(text)
    across, down = ("XYZ".index("XYZ"["ijk".index(c)]) for c in out)
    layer = 3 - across - down
    for e in range(ne):
        text.append("Total Energy Bin\n\n" if ne > 1 and e == ne - 1 else
                    f"Energy Bin: {energies[e]:9.2E} - {energies[e + 1]:8.2E} MeV\n\n")
        for t in range(nt):
            if times:
                text.append("Total Time Bin\n\n" if nt > 1 and t == nt - 1 else
                            f"Time Bin: {times[t]:9.2E} - {times[t + 1]:8.2E} shakes\n\n")
            for k in range(values.shape[2 + layer]):
                text.append(f"  {'XYZ'[layer]} bin:{edges[layer][k]:11.2f}   -{edges[layer][k + 1]:9.2f}\n\n")
                for name, array, form in ((f"Tally Results:  {'XYZ'[across]} (across) by {'XYZ'[down]} (down)", values, number),
                                          ("Relative Errors", errors, lambda v: f" {v:.5f}    ")):
                    table = np.moveaxis(array[e, t], (layer, down, across), (0, 1, 2))[k]
                    text.append(f"     {name}\n         " + "".join(f"{m:12.2f}" for m in middles[across]) + "\n")
                    for middle, row in zip(middles[down], table):
                        text.append(f"{middle:12.2f} " + "".join(form(v) for v in row).rstrip() + "\n")
                    text.append("\n")
                text.append("\n")
    return "".join(text)


# ---------------------------------------------------------------- the tiny mesh of the tests

EDGES = [(-1.5, -0.5, 0.5, 1.5), (0.0, 2.0, 4.0, 7.0, 8.0), (10.0, 20.0, 30.0)]     # 3 x 4 x 2 cells
ENERGIES = (0.0, 6.25e-7, 0.1, 20.0)


def expected(groups=4):
    """Every cell has its own value, some negative, one with a three-digit exponent."""
    g, x, y, z = np.indices((groups, 3, 4, 2))
    values = (1000 * g + 100 * x + 10 * y + z + 1) * 1e-6 * np.where((x + y + z) % 2, -1, 1)
    values[0, 0, 0, 0] = 1.5e-104
    return values, (g + 1) * 0.01 + 0.001 * (x + y + z)


def write_formats(folder):
    os.makedirs(folder, exist_ok=True)

    def save(name, text):
        with open(os.path.join(folder, name), "w", newline="\n") as f:
            f.write(text)

    values, errors = expected()
    for out in ("col", "cf", "ij", "ik", "jk"):
        save(f"fmesh_{out}", head("All formats") + fmesh(4, EDGES, ENERGIES, values[:, None], errors[:, None], out))
    # Two energies and two times, plus totals: 9 groups.
    values, errors = expected(9)
    for out in ("col", "ij"):
        save(f"fmesh_time_{out}", head("Time bins") + fmesh(
            14, EDGES, (0.0, 1.0, 20.0), values.reshape(3, 3, 3, 4, 2), errors.reshape(3, 3, 3, 4, 2), out,
            (-1e36, 1e3, 1e8)))

    values, errors = expected(1)
    pairs = [number(v) + f"{e:7.4f}" for v, e in zip(values[0].ravel("F"), errors[0].ravel("F"))]
    lines = ["mcnpx    2.7.0  12/24/26 12:00:00     2      1000000    1", " All formats", "ntal     1", "    1",
             "tally    1    1   -1", "f       24    0    3    4    2"]
    lines += ["".join(f"{v:13.5E}" for v in e) for e in EDGES]
    lines += [f"{c}        1" for c in "dusmcet"] + ["vals"]
    lines += ["".join(pairs[i:i + 4]) for i in range(0, len(pairs), 4)] + ["tfc    0       1       1", ""]
    save("tmesh_mctal", "\n".join(lines))

    values, errors = expected(3)
    text, i = "\nDET14 = [\n", 0
    for (g, z, y, x) in np.ndindex(3, 2, 4, 3):
        i += 1
        text += f"{i:5d}{g + 1:5d}" + "    1" * 5 + f"{z + 1:5d}{y + 1:5d}{x + 1:5d} {values[g, x, y, z]:12.5E} {errors[g, x, y, z]:.5f} \n"
    for name, e in zip("EXYZ", (ENERGIES, *EDGES)):
        text += f"];\n\nDET14{name} = [\n" + "".join(f"{a:12.5E} {b:12.5E} {(a + b) / 2:12.5E}\n" for a, b in zip(e, e[1:]))
    save("serpent_det0.m", text + "];\n")


# ---------------------------------------------------------------- the demo core

def demo():
    n, nz = 44, 8
    edges = [np.linspace(-66, 66, n + 1), np.linspace(-66, 66, n + 1), np.linspace(0, 160, nz + 1)]
    x, y, z = np.meshgrid(*[(e[1:] + e[:-1]) / 2 for e in edges], indexing="ij")
    r = np.hypot(x, y)
    # Hexagonal lattice of fuel assemblies, 15 cm apart, with an empty channel in the middle.
    pin = np.zeros(x.shape, bool)
    for i in range(-4, 5):
        for j in range(-4, 5):
            cx, cy = 15 * (i + j / 2), 15 * j * np.sqrt(3) / 2
            if 0 < np.hypot(cx, cy) < 47:
                pin |= np.hypot(x - cx, y - cy) < 5.2
    core = np.cos(np.minimum(r / 62, 1) * np.pi / 2) * np.cos((z - 80) / 190 * np.pi) + 1e-3
    reflector = np.exp(-((r - 54) / 9) ** 2) * np.cos((z - 80) / 190 * np.pi)
    noise = np.random.default_rng(1)
    flux = np.stack([core * np.where(pin, 0.35, 0.9) + 0.45 * reflector,        # thermal, epithermal, fast
                     core * np.where(pin, 0.9, 1.0),
                     core * np.where(pin, 1.5, 0.7)]) * 2e-4
    absorption = np.array([0.09, 0.012, 0.002])[:, None, None, None]
    fission = np.array([0.14, 0.01, 0.003])[:, None, None, None]
    scattering = np.array([1.2, 0.6, 0.25])[:, None, None, None]
    text = head("Demo core (invented data, not a real reactor)")
    for tally, values in ((4, flux), (14, flux * absorption * np.where(pin, 3, 1)),
                          (24, flux * fission * pin), (34, flux * scattering)):
        errors = np.where(values > 0, np.clip(2e-4 / np.sqrt(flux + 1e-12), 0.002, 1), 0)
        values = values * np.exp(errors * noise.normal(size=values.shape).clip(-2, 2))
        total = values.sum(0, keepdims=True)
        error = np.sqrt(((values * errors) ** 2).sum(0, keepdims=True)) / np.where(total > 0, total, 1)
        text += fmesh(tally, edges, ENERGIES[:1] + ENERGIES[1:], np.concatenate([values, total])[:, None],
                      np.concatenate([errors, error])[:, None], "ij")
    return text


if __name__ == "__main__":
    write_formats(os.path.join(HERE, "formats"))
    with open(os.path.join(HERE, "demo_core.meshtal.gz"), "wb") as f:
        f.write(gzip.compress(demo().encode(), 9, mtime=0))
