# Mehtal Viewer

Displays mesh tallies (MCNP, MCNPX, Serpent) on Windows 10 and 11. It works like the
[MeshTal Viewer of the OECD Nuclear Energy Agency](https://www.oecd-nea.org/jcms/pl_32456/meshtal-viewer),
but without Java. It is an independent program, written from scratch, and not affiliated with the NEA.

There are two versions with the same window and the same features:

| | C# (recommended) | Python |
|---|---|---|
| Program | `MehtalViewer.exe`, 0.1 MB | `MehtalViewer-Python.exe`, about 30 MB |
| To install first | nothing: the .NET Framework 4.7.2 it uses is part of Windows 10 since version 1803 (2018) | nothing: Python is inside the program |
| 3D views | 5 to 6 times faster | fine for most meshes |
| Memory for a very large file | less than its size as text | about twice its size as text |
| Source | [`csharp/`](csharp) | [`python/`](python), also runs directly: see below |

Download either program from the [Releases](../../releases) page and start it. They are not signed, so Windows may
show a blue SmartScreen message the first time: choose *More info*, then *Run anyway*.

## Use

Open a file with the `...` button; [`samples/demo_core.meshtal.gz`](samples) is an invented core to try.
A second file, or the same one again, can be opened as B to display A - B, A / B, (A - B) / B, A + B or A * B.

- **2D Slice**: colour map, with a plot along X, Y, Z or energy through the cross-hair. Left button: move the
  cross-hair. Right button: pan. Wheel: zoom.
- **2D Surf.**: the slice as a landscape (`SURFACE`, `LEGO_PLOT`, `FLYING_SURFACE`).
- **3D View**: the whole mesh, with a corner cut out by the three sliders.
- **3D Iso-surface**: the surface at the threshold set by the slider.
- In 3D: left button rotates, right button moves, wheel zooms. In 2D Surf. and 3D Iso-surface, *3D transparency* lets you
  look through the surface.
- **XForm** changes coordinates, energies or values with x' = a x + b.
- **Paste X,Y,Z,Value data** shows points copied from a spreadsheet as coloured dots.
- A right click on any view saves it as a PNG image.

## Files it reads

All of them plain, or compressed as `.gz` or `.zip`, whatever their name. Before one with more than 300 MB of text, the
program asks, because it might take some time to open. Values such as `NaN` or `Infinity` show as empty grey cells.

- MCNP `FMESH` tallies (`meshtal`): `OUT=` `col`, `cf`, `ij`, `ik` and `jk`, with energy and time bins
- MCNPX / MCNP6 `TMESH` tallies (`RMESH`), from the text `mctal` file, with one keyword per card
- Serpent Cartesian detectors (`_det0.m`)

Not supported:

- cylindrical and spherical meshes (the NEA viewer does not show them either)
- DANTSYS / PARTISN `rmflux` files: I found neither a description nor an example of this format
- `mdata` files, binary or converted with `gridconv`: use `mctal` instead
- MCNP 6.3 HDF5 files

## Run the Python version without the exe

With Python 3.9 or later:

    pip install "numpy>=1.23" "pillow>=10.1"
    python python/mehtal_viewer.pyw

## Build and test

    dotnet build csharp -c Release -o dist
    dotnet build csharp/tests -c Release
    csharp\tests\bin\Release\net472\Tests.exe samples

    python python/test_viewer.py
    pip install pyinstaller
    pyinstaller --onefile --windowed --name MehtalViewer-Python python/mehtal_viewer.pyw

`samples/make_samples.py` writes the sample files. Every merge into `main` builds both programs on Windows, tries them
there, and puts them on the Releases page.

-Ahmed I.
