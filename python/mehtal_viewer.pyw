"""Mehtal Viewer: displays MCNP and Serpent mesh tallies. Needs Python 3.9, numpy 1.23, Pillow 10.1 or later."""
import math
import os
import re
import sys
import threading
import time
import tkinter as tk
import traceback
from tkinter import filedialog, font as tkfont, messagebox, ttk

try:
    import numpy as np
    from PIL import Image, ImageDraw, ImageTk
except ImportError as error:
    tk.Tk().withdraw()
    messagebox.showerror("Mehtal Viewer", f"{error}\n\nInstall what is missing with:\n\npip install numpy pillow")
    sys.exit(1)

import mesh
import render
from mesh import group_text, number_text

APP = "Mehtal Viewer"
VIEWS = ("2D Slice", "2D Surf.", "3D View", "3D Iso-surface")
SLICE, SURFACE, BOX, ISO = range(4)
LARGE = 300e6                                           # bytes of text, read in several seconds
POVS = {"TOP (X-Y)": (0, 1, 2), "FRONT (X-Z)": (0, 2, 1), "SIDE (Y-Z)": (1, 2, 0)}   # across, up, sliced
HINTS = ("Left button: move the cross-hair    Right button: pan    Wheel: zoom    Right click: save",
         "Left button: rotate    Right button: move    Wheel: zoom    Right click: save")
IDENTITY = {axis: (1.0, 0.0) for axis in ("X", "Y", "Z", "Energy", "Value")}


class Slider(tk.Canvas):
    """A vertical slider with one position per label, the first at the bottom."""

    def __init__(self, parent, moved):
        self.font = tkfont.nametofont("TkDefaultFont")
        self.line = self.font.metrics("linespace")
        super().__init__(parent, highlightthickness=1, takefocus=True)
        self.moved = moved
        self.set([""], 0)
        self.bind("<Configure>", lambda _: self.draw())
        for event in ("<Button-1>", "<B1-Motion>"):
            self.bind(event, self._drag)
        for event, step in (("<Up>", 1), ("<Down>", -1), ("<Button-4>", 1), ("<Button-5>", -1)):
            self.bind(event, lambda _, step=step: self.go(self.index + step))
        self.bind("<MouseWheel>", lambda e: self.go(self.index + (1 if e.delta > 0 else -1)))

    def set(self, labels, index):
        self.labels, self.index = labels, index
        widest = max(self.font.measure(line) for label in ["100.0 keV", *labels] for line in label.split("\n"))
        self.config(width=widest + 30)
        self.draw()

    def go(self, index):
        index = min(max(index, 0), len(self.labels) - 1)
        if index != self.index:
            self.index = index
            self.draw()
            self.moved(index)

    def _span(self):
        margin = self.line + 4
        return self.winfo_height() - margin, self.winfo_height() - 2 * margin     # bottom, length

    def _drag(self, event):
        self.focus_set()
        bottom, length = self._span()
        self.go(round((bottom - event.y) / max(length, 1) * (len(self.labels) - 1)))

    def draw(self):
        self.delete("all")
        bottom, length = self._span()
        last = len(self.labels) - 1
        gap = length / last if last else length
        every = max(1, math.ceil((2 * self.line + 4) / max(gap, 0.01)))
        self.create_rectangle(9, bottom - length, 12, bottom, fill="#e0e0e0", outline="#a0a0a0")
        for i, label in enumerate(self.labels):
            near = abs(i - self.index) * gap < 2 * self.line        # the current position always has its label
            if label and (i == self.index or i % every == 0 and not near):
                y = bottom - i * gap
                self.create_line(20, y, 25, y, fill="#808080")
                self.create_text(28, y, text=label, anchor="w", font=self.font)
        y = bottom - self.index * gap
        self.create_polygon(3, y - 6, 14, y - 6, 20, y, 14, y + 6, 3, y + 6, fill="#0078d7")


class App(tk.Tk):
    def __init__(self, paths=()):
        super().__init__()
        self.title(APP)
        render.dpi = self.winfo_fpixels("1i") / 96
        margin = round(80 * render.dpi)                 # for the taskbar and the title bar
        self.geometry("{}x{}".format(min(round(1040 * render.dpi), self.winfo_screenwidth()),
                                     min(round(760 * render.dpi), self.winfo_screenheight() - margin)))
        self.meshes = {"A": [], "B": []}
        self.factors = {"A": dict(IDENTITY), "B": dict(IDENTITY)}
        self.titles = {"A": "", "B": ""}
        self.mesh, self.message = None, "Open a mesh tally file with the ... button."
        self.reading = None                             # shown while a file is read
        self.group, self.at, self.cut, self.level = 0, [0, 0, 0], [0, 0, 0], 0.3
        self.camera, self.zoom, self.centre = render.Camera(), 1.0, None
        self.points, self.table, self.pending, self.mouse = [], (None, None), None, None
        self.drawn = 0.0                                # when the view was last drawn

        self.font = tkfont.nametofont("TkDefaultFont")
        self.status = ttk.Label(self, padding=(6, 2))
        self.status.pack(side="bottom", fill="x")
        self.status.bind("<Tab>", lambda _: "break")    # it has the focus while a file is read
        self._build_left()
        self._build_right()
        self._build_centre()
        self.change_view()
        self.after(50, lambda: [self.open(slot, path) for slot, path in zip("AB", paths)])

    def report_callback_exception(self, *error):
        """Tk calls this for errors nobody expected; without a console they would go unseen."""
        try:
            self.winfo_exists()
        except tk.TclError:                             # the window was closed while something was going on
            os._exit(0)
        messagebox.showerror(APP, "".join(traceback.format_exception(*error)), parent=self)

    # ------------------------------------------------------------ widgets

    def _build_left(self):
        left = ttk.Frame(self, padding=4)
        left.pack(side="left", fill="y")
        left.rowconfigure(1, weight=1)

        def group(title, row):
            frame = ttk.LabelFrame(left, text=title, padding=4)
            frame.grid(row=row, sticky="nsew", pady=2)
            frame.columnconfigure(1, weight=1)
            return frame

        def choice(parent, values, command):
            box = ttk.Combobox(parent, values=list(values), state="readonly", width=14)
            box.current(0)
            box.bind("<<ComboboxSelected>>", lambda _: command())
            return box

        files = group("Files", 0)
        self.paths = {}
        for row, slot in enumerate("AB"):
            ttk.Label(files, text=slot + ":").grid(row=row, column=0)
            self.paths[slot] = entry = ttk.Entry(files, width=38)
            entry.grid(row=row, column=1, sticky="ew", padx=2, pady=1)
            entry.bind("<Return>", lambda _, slot=slot: self.open(slot, self.paths[slot].get().strip(' "')))
            ttk.Button(files, text="...", width=3, command=lambda slot=slot: self.browse(slot)).grid(row=row, column=2)

        display = group("Display", 1)
        display.columnconfigure(0, weight=1)
        buttons = ttk.Frame(display)
        buttons.grid(row=0, columnspan=2, sticky="w")
        self.transforms, self.lists, self.list_frames = {}, {}, {}
        for row, slot in enumerate("AB"):
            self.transforms[slot] = ttk.Button(buttons, text=f"XForm {slot} coord.",
                                               command=lambda slot=slot: self.mesh and Transform(self, slot))
            self.transforms[slot].grid(row=0, column=row, padx=(0, 4))
            self.list_frames[slot] = frame = ttk.Frame(display)
            frame.grid(row=2 + row, columnspan=2, sticky="nsew", pady=2)
            self.lists[slot] = box = tk.Listbox(frame, height=4, exportselection=False, activestyle="none",
                                                font="TkDefaultFont")
            bar = ttk.Scrollbar(frame, command=box.yview)
            box.config(yscrollcommand=bar.set)
            bar.pack(side="right", fill="y")
            box.pack(side="left", fill="both", expand=True)
            box.bind("<<ListboxSelect>>", lambda _: self.show_tally())
        self.show = ttk.Frame(display)
        self.show.grid(row=1, columnspan=2, sticky="ew", pady=2)
        ttk.Label(self.show, text="Show: ").pack(side="left")
        self.operation = choice(self.show, mesh.OPERATIONS, self.show_tally)
        self.operation.pack(side="left")
        self.info = ttk.Label(display, justify="left", wraplength=300 * render.dpi)
        self.info.grid(row=4, columnspan=2, sticky="w")
        self._show_slots()

        data = group("Data", 2)
        self.paste_button = ttk.Button(data, text="Paste X,Y,Z,Value data", command=self.paste)
        self.paste_button.pack()

        view = group("View", 3)
        self.err, self.grid_on = tk.BooleanVar(self), tk.BooleanVar(self)
        self.pov = choice(view, POVS, self.change_pov)
        self.zoom_scale = ttk.Scale(view, to=100, command=self.slide_zoom)
        self.show_err = ttk.Checkbutton(view, text="Show Rel.Err.", variable=self.err, command=self.redraw)
        self.show_grid = ttk.Checkbutton(view, text="Show grid", variable=self.grid_on, command=self.redraw)
        self.plot_axis = choice(view, ("X", "Y", "Z", "Energy"), self.redraw)
        self.style = choice(view, ("SURFACE", "LEGO_PLOT", "FLYING_SURFACE"), self.redraw)
        self.transparency = ttk.Scale(view, to=95, command=lambda _: self.redraw(moving=True))
        self.show_err.grid(row=2, column=0, sticky="w")
        self.show_grid.grid(row=2, column=1, columnspan=2, sticky="w", padx=8)
        self.rows = {}
        for row, label, widget in (
                (0, "PoV:", self.pov), (1, "Zoom:", self.zoom_scale), (3, "Plot horiz. axis:", self.plot_axis),
                (4, "3D render:", self.style), (5, "3D transparency:", self.transparency)):
            self.rows[widget] = ttk.Label(view, text=label), widget
            self.rows[widget][0].grid(row=row, column=0, sticky="w")
            widget.grid(row=row, column=1, sticky="ew", pady=1)
        ttk.Button(view, text="Fit", width=4, command=self.fit).grid(row=1, column=2, padx=(4, 0))

        color = group("Color scale", 4)
        color.columnconfigure(1, weight=0)
        self.colormap = choice(color, render.COLORMAPS, self.redraw)
        self.colormap.grid(row=0, columnspan=5, sticky="ew")
        self.custom, self.per_slice, self.log = (tk.BooleanVar(self) for _ in range(3))
        ttk.Checkbutton(color, text="Custom bounds:", variable=self.custom, command=self.redraw).grid(row=1, sticky="w")
        self.bounds = [ttk.Entry(color, width=9) for _ in range(2)]
        self.bounds[0].grid(row=1, column=1)
        ttk.Label(color, text="-").grid(row=1, column=2)
        self.bounds[1].grid(row=1, column=3)
        self.per_slice_box = ttk.Checkbutton(color, text="Per slice color scale", variable=self.per_slice,
                                             command=self.redraw)
        self.per_slice_box.grid(row=2, columnspan=4, sticky="w")
        ttk.Checkbutton(color, text="Log color scale", variable=self.log, command=self.redraw).grid(row=3, sticky="w")
        self.decades = ttk.Spinbox(color, from_=0.5, to=30, increment=0.5, width=6, command=self.redraw)
        self.decades.set("2.0")
        self.decades.grid(row=3, column=1)
        ttk.Label(color, text="decades").grid(row=3, column=2, columnspan=2, sticky="w")
        for entry in (*self.bounds, self.decades):
            for event in ("<Return>", "<FocusOut>"):
                entry.bind(event, lambda _: self.redraw())

    def _build_right(self):
        right = ttk.Frame(self, padding=(4, 26, 6, 0))
        right.pack(side="right", fill="y")
        self.bar = tk.Canvas(right, width=self.font.measure("8.64121E-7") + 4, highlightthickness=0)
        self.bar.pack(side="right", fill="y")
        self.bar.bind("<Configure>", lambda _: self.redraw())
        self.energy = Slider(right, self.set_group)
        self.energy.pack(side="right", fill="y")
        self.sliders = []
        frame = ttk.Frame(right)
        frame.pack(side="right", fill="y")
        frame.columnconfigure(0, weight=1)
        for i in range(3):                              # one, or three for the corner of the 3D view
            frame.rowconfigure(i, weight=1)
            self.sliders.append(Slider(frame, lambda index, i=i: self.slide(i, index)))

    def _build_centre(self):
        centre = ttk.Frame(self, padding=(0, 4, 0, 0))
        centre.pack(fill="both", expand=True)
        self.tabs = ttk.Notebook(centre, height=1)
        for name in VIEWS:
            self.tabs.add(ttk.Frame(self.tabs), text=name)
        self.tabs.pack(fill="x")
        self.tabs.bind("<<NotebookTabChanged>>", lambda _: self.change_view())
        self.canvas = canvas = tk.Canvas(centre, bg="black", highlightthickness=0, cursor="crosshair")
        canvas.pack(fill="both", expand=True)
        canvas.bind("<Configure>", lambda _: self.redraw())
        canvas.bind("<Button-1>", self.press)
        canvas.bind("<B1-Motion>", self.drag)
        canvas.bind("<Button-3>", self.press)
        canvas.bind("<B3-Motion>", self.pan)
        canvas.bind("<ButtonRelease-3>", self.menu)
        canvas.bind("<MouseWheel>", lambda e: self.wheel(e, 1 if e.delta > 0 else -1))
        canvas.bind("<Button-4>", lambda e: self.wheel(e, 1))
        canvas.bind("<Button-5>", lambda e: self.wheel(e, -1))
        canvas.bind("<Motion>", self.hover)
        self.popup = tk.Menu(self, tearoff=False)
        self.popup.add_command(label="Save as...", command=self.save)

    # ------------------------------------------------------------ files and tallies

    def browse(self, slot):
        path = filedialog.askopenfilename(parent=self, title=f"Mesh tally file {slot}")
        if path:
            self.open(slot, path)

    def open(self, slot, path):
        """Loads a file into slot A or B; an empty path unloads it."""
        title, found = "", []
        if path:
            try:
                if not self.accept(path):
                    return
                title, found = self.wait_for(lambda: mesh.open_file(path), f"Reading {path} ...")
            except Exception as error:                  # whatever is wrong with the file, say so and carry on
                messagebox.showerror(APP, f"Cannot open {path}\n\n{str(error) or 'Not enough memory.'}", parent=self)
                return
        self.meshes[slot], self.titles[slot], self.factors[slot] = found, title, dict(IDENTITY)
        self.paths[slot].delete(0, "end")
        self.paths[slot].insert(0, path)
        self.paths[slot].xview_moveto(1)
        self.lists[slot].delete(0, "end")
        self.lists[slot].insert("end", *(m.name for m in found))
        self.lists[slot].selection_set(0)
        names = [name for name in self.titles.values() if name]
        self.title(" / ".join([*dict.fromkeys(names)]) + f" - {APP}" if names else APP)
        self._show_slots()
        self.show_tally()

    def _show_slots(self):
        """Shows the controls of the files that are loaded."""
        loaded = [slot for slot in "AB" if self.meshes[slot]] or ["A"]
        for slot in "AB":
            for widget in (self.transforms[slot], self.list_frames[slot]):
                widget.grid() if slot in loaded else widget.grid_remove()
            self.list_frames[slot].master.rowconfigure(2 + "AB".index(slot), weight=int(slot in loaded),
                                                       minsize=2 * self.font.metrics("linespace") if slot in loaded else 0)
        self.show.grid() if len(loaded) == 2 else self.show.grid_remove()

    def accept(self, path):
        """Asks before a file that takes a while to read."""
        size = mesh.text_size(path)
        if size < LARGE:
            return True
        size = f"{size / 1e9:.1f} GB" if size >= 1e9 else f"{size / 1e6:.0f} MB"
        text = f"{os.path.basename(path)} is a large file: {size} of text.\n\nIt might take some time to open."
        return Question(self, text).answer

    def wait_for(self, work, what):
        """The result of work(), which runs in the background: until it is there, the window can
        be moved or closed, but clicks and keys do nothing."""
        result = []

        def run():
            try:
                result.append(work())
            except Exception as error:
                result.append(error)

        thread = threading.Thread(target=run, daemon=True)
        thread.start()
        thread.join(0.2)                                # mostly that is all it takes
        if thread.is_alive():
            self.reading = what
            self.redraw()
            self.config(cursor="watch")
            if self.winfo_viewable():                   # not minimised: Tk would refuse
                self.status.grab_set()
            self.status.focus_set()
            while thread.is_alive():
                thread.join(0.02)
                self.update()                           # fails if the window was closed: see report_callback_exception
            self.status.grab_release()
            self.config(cursor="")
            self.reading = None
            self.redraw()
        if isinstance(result[0], Exception):
            raise result[0]
        return result[0]

    def selected(self, slot):
        return self.meshes[slot][(self.lists[slot].curselection() or (0,))[0]]

    def show_tally(self):
        """Displays what is selected in the lists."""
        before, self.table = self.mesh, (None, None)
        self.mesh, self.message = None, "Open a mesh tally file with the ... button."
        try:
            picked = {slot: self.selected(slot) for slot in "AB" if self.meshes[slot]}
            self.wait_for(lambda: [tally.load() for tally in picked.values()], "Reading the tally ...")
            picked = [mesh.transform(tally, self.factors[slot]) for slot, tally in picked.items()]
            if picked:
                self.mesh = mesh.combine(*picked, self.operation.get()) if len(picked) == 2 else picked[0]
        except Exception as error:                      # same here, for the tally
            self.message = str(error) or "Not enough memory for this tally."
        if not self.mesh:
            self.info.config(text=self.message if any(self.meshes.values()) else "")
            self.redraw()
            return
        m = self.mesh
        shape = m.values.shape[1:]
        if not before or [list(e) for e in before.edges] != [list(e) for e in m.edges]:
            self.at, self.cut = [n // 2 for n in shape], [n // 2 for n in shape]
            self.zoom, self.centre = 1.0, None
            self.zoom_scale.set(0)
        if not before or len(before.groups) != len(m.groups):
            self.group = len(m.groups) - 1
        spans = [" , ".join(number_text(f(a)) if np.isfinite(a).any() else "-" for f in (np.nanmin, np.nanmax))
                 for a in (m.values, m.errors)]
        self.info.config(text="{}\nValues range = [{}]\nRel.Err. range = [{}]".format("x".join(map(str, shape)), *spans))
        labels = ["\n".join(reversed(group_text(g).split(" - "))) for g in m.groups]
        self.energy.set(labels, self.group)
        self.update_sliders()
        self.redraw()

    def paste(self):
        """Overlays X, Y, Z, value rows from the clipboard as dots; a second click removes them."""
        if self.points:
            self.points = []
        else:
            try:
                lines = self.clipboard_get().splitlines()
            except tk.TclError:
                lines = []
            # Where columns are separated otherwise, a comma can only be a decimal one.
            lines = [line.replace(",", ".") if "\t" in line or ";" in line else line for line in lines]
            rows = [re.split(r"[\s;,]+", line.strip()) for line in lines]
            for row in rows:
                try:
                    self.points.append([float(v) for v in row[:4]] if len(row) > 3 else [])
                except ValueError:
                    pass                                # a heading
            self.points = [p for p in self.points if p and all(abs(v) < 1e150 for v in p)]
            if not self.points:
                messagebox.showinfo(APP, "Copy rows of X, Y, Z and value first, from a spreadsheet or a text file.",
                                    parent=self)
        self.paste_button.config(text="Remove X,Y,Z,Value data" if self.points else "Paste X,Y,Z,Value data")
        self.redraw()

    # ------------------------------------------------------------ what is displayed

    @property
    def view(self):
        return self.tabs.index("current")

    def axes(self):
        """The mesh axes shown across, shown up, and sliced."""
        return POVS[self.pov.get()]

    def data(self):
        """The values, or their errors, of the current energy bin."""
        show_errors = self.err.get() and self.view != ISO
        return (self.mesh.errors if show_errors else self.mesh.values)[self.group]

    def cells(self):
        """The current slice."""
        return np.take(self.data(), self.at[self.axes()[2]], axis=self.axes()[2])

    def scale(self):
        data = self.cells() if self.per_slice.get() and self.view in (SLICE, SURFACE) else self.data()
        low, high = (np.nanmin(data), np.nanmax(data)) if np.isfinite(data).any() else (0.0, 1.0)
        try:
            decades = min(max(float(self.decades.get()), 0.1), 30.0) if self.log.get() else None
        except ValueError:
            decades = 2.0
        if self.custom.get():
            try:
                bounds = [float(entry.get()) for entry in self.bounds]
                if bounds[0] < bounds[1]:
                    low, high = bounds
                    decades = math.log10(high / low) if decades and low > 0 else decades
            except ValueError:
                pass                                    # not filled in yet
        return render.Scale(float(low), float(high), self.colormap.get(), decades)

    def slice_points(self):
        across, up, sliced = self.axes()
        low, high = self.mesh.edges[sliced][self.at[sliced]:][:2]
        return [(p[across], p[up], p[3]) for p in self.points if low <= p[sliced] <= high]

    def frame(self, size):
        across, up, _ = self.axes()
        return render.Frame(size, (self.mesh.edges[across], self.mesh.edges[up]), self.zoom, self.centre)

    def sizes(self, size=None):
        """Splits the display between the slice and the plot under it."""
        w, h = size or (max(self.canvas.winfo_width(), 1), max(self.canvas.winfo_height(), 1))
        plot = round(min(160 * render.dpi, h * 0.35))
        return (w, h - plot), (w, plot)

    def picture(self, size, scale, detail=1):
        """The current view as an image."""
        m, view = self.mesh, self.view
        across, up, sliced = self.axes()
        plane = m.edges[across], m.edges[up]
        if view == SLICE:
            top, bottom = self.sizes(size)
            cross = [(e[i] + e[i + 1]) / 2 for e, i in zip(plane, (self.at[across], self.at[up]))]
            image = Image.new("RGB", size, "white")
            image.paste(render.slice_view(self.cells(), plane, scale, self.frame(top), cross, self.grid_on.get(),
                                          self.slice_points()), (0, 0))
            image.paste(self.plot(bottom, scale), (0, top[1]))
            return image
        if view == SURFACE:
            image = render.surface_view(size, self.cells(), plane, ("XYZ"[across], "XYZ"[up]), scale, self.camera,
                                        self.style.get(), 1 - self.transparency.get() / 100, self.grid_on.get(),
                                        self.slice_points(), detail)
            edges = m.edges[sliced][self.at[sliced]:][:2]
            extra = "{}: [{},{}]".format("XYZ"[sliced], *map(number_text, edges))
        elif view == BOX:
            image = render.box_view(size, self.data(), m.edges, scale, self.camera, self.cut, self.points, detail)
            extra = "Cut: X > {}, Y < {}, Z > {}".format(*(number_text(e[c]) for e, c in zip(m.edges, self.cut)))
        else:
            key = (self.group, scale.low, scale.high, scale.log)
            if self.table[0] != key:
                self.table = key, render.iso_table(scale.fraction(self.data()), m.edges)
            image = render.iso_view(size, self.table[1], m.edges, scale, self.level, self.camera, self.points, detail,
                                    1 - self.transparency.get() / 100)
            extra = f"Threshold: {number_text(scale.value(self.level))}"
        lines = [m.name, m.info, "E: " + group_text(m.groups[self.group]), extra]
        ImageDraw.Draw(image).text((8, 4), "\n".join(line for line in lines if line), "white", render.font(12))
        return image

    def plot(self, size, scale):
        """The values through the cross-hair, along the chosen axis."""
        m, name = self.mesh, self.plot_axis.get()
        x, y, z = self.at
        decades = math.log10(scale.high / scale.low) if scale.log else None
        quantity = "Rel.Err." if self.err.get() else "Value"
        if name == "Energy":
            bins = [i for i, g in enumerate(m.groups) if not isinstance(g, str)]
            edges = [m.groups[i][0] for i in bins[:1]] + [m.groups[i][1] for i in bins]
            if not mesh.possible(edges) or edges[-1] <= 0:
                image = Image.new("RGB", size, "white")
                ImageDraw.Draw(image).text((8, 8), "This tally has no plain energy bins.", "black", render.font(12))
                return image
            line = (m.errors if self.err.get() else m.values)[bins, x, y, z]
            here = self.group if self.group in bins else None
            return render.plot_view(size, edges, line, here, name, quantity, log=True, decades=decades)
        axis = "XYZ".index(name)
        where = [x, y, z]
        where[axis] = slice(None)
        return render.plot_view(size, m.edges[axis], self.data()[tuple(where)], self.at[axis], f"{name} (cm)", quantity,
                                decades=decades)

    def redraw(self, moving=False):
        """Draws the view once all clicks and turns of the wheel are dealt with, but ten times a second
        while the mouse moves on. While something moves, the 3D views are first drawn coarsely."""
        if self.pending:
            self.after_cancel(self.pending)
        coarse = moving and self.view != SLICE
        if moving and time.monotonic() - self.drawn > 0.1:
            self.draw(coarse)
        else:
            self.pending = self.after_idle(self.draw, coarse)

    def draw(self, coarse=False):
        self.pending = self.after(250, self.draw) if coarse else None
        size = self.canvas.winfo_width(), self.canvas.winfo_height()
        rays = 2e5 if self.view == BOX else 6e4         # drawn in under 0.1 s
        detail = max(1, round(math.sqrt(size[0] * size[1] / rays))) if coarse else 1
        self.canvas.delete("all")
        self.bar.delete("all")
        if min(size) < 50:
            return
        if self.reading or not self.mesh:
            self.canvas.create_text(size[0] / 2, size[1] / 2, text=self.reading or self.message, fill="white",
                                    width=size[0] * 0.8)
            return
        try:
            scale = self.scale()
            self.image = ImageTk.PhotoImage(self.picture(size, scale, detail), master=self)
            self.canvas.create_image(0, 0, image=self.image, anchor="nw")
            self.draw_bar(scale)
        except Exception as error:                      # an error box would come back at every redraw
            self.canvas.create_text(size[0] / 2, size[1] / 2, text=f"This view cannot be drawn.\n\n{error}", fill="white",
                                    width=size[0] * 0.8)
        self.drawn = time.monotonic()

    def draw_bar(self, scale):
        w, h = self.bar.winfo_width(), self.bar.winfo_height()
        self.bar_image = ImageTk.PhotoImage(Image.fromarray(scale.colors[::-1, None]).resize((w, h), Image.BILINEAR),
                                            master=self)
        self.bar.create_image(0, 0, image=self.bar_image, anchor="nw")
        line = self.font.metrics("linespace")
        free = 0                                        # where there is room for the next label
        for tick in reversed(scale.ticks(max(3, h // (line + 10)))):
            fraction = float(scale.fraction(np.float64(tick)))
            y = h - 1 - fraction * (h - 1)
            r, g, b = (int(c) for c in scale.colors[round(fraction * 255)])
            ink = "black" if 0.3 * r + 0.59 * g + 0.11 * b > 90 else "white"
            self.bar.create_line(0, y, w, y, fill=ink)
            top = y - line if y > line else y + 1
            if top >= free:
                self.bar.create_text(3, top, text=number_text(tick), anchor="nw", fill=ink, font=self.font)
                free = top + line

    # ------------------------------------------------------------ controls

    def change_view(self):
        """Shows the controls that go with the selected view."""
        view = self.view
        shown = {self.plot_axis: view == SLICE, self.style: view == SURFACE,
                 self.transparency: view in (SURFACE, ISO)}
        for widget, visible in shown.items():
            for part in self.rows[widget]:
                part.grid() if visible else part.grid_remove()
        usable = {self.pov: view in (SLICE, SURFACE), self.zoom_scale: view == SLICE, self.show_err: view != ISO,
                  self.show_grid: view in (SLICE, SURFACE), self.per_slice_box: view in (SLICE, SURFACE)}
        for widget, on in usable.items():
            widget.state(["!disabled" if on else "disabled"])
        for i, slider in enumerate(self.sliders):
            slider.grid(row=i, sticky="ns") if i == 0 or view == BOX else slider.grid_remove()
        self.sliders[0].master.rowconfigure((1, 2), weight=1 if view == BOX else 0)
        self.status.config(text=HINTS[min(view, 1)])
        self.update_sliders()
        self.redraw()

    def update_sliders(self):
        if not self.mesh:
            return
        edges = [[number_text(v) for v in e] for e in self.mesh.edges]
        if self.view == BOX:
            for axis, slider in enumerate(self.sliders):
                slider.set([f"{'XYZ'[axis]} {v}" for v in edges[axis]], self.cut[axis])
        elif self.view == ISO:
            self.sliders[0].set([""] * 201, round(self.level * 200))
        else:
            sliced = self.axes()[2]
            self.sliders[0].set([f"{high}\n{low}" for low, high in zip(edges[sliced], edges[sliced][1:])],
                                self.at[sliced])

    def slide(self, which, index):
        if not self.mesh:
            return
        # A click right after one on a tab or the PoV may still find the old positions, hence min().
        if self.view == BOX:
            self.cut[which] = min(index, len(self.mesh.edges[which]) - 1)
        elif self.view == ISO:
            self.level = max(index, 1) / 200
        else:
            sliced = self.axes()[2]
            self.at[sliced] = min(index, len(self.mesh.edges[sliced]) - 2)
        self.redraw(moving=True)

    def set_group(self, index):
        self.group = index
        self.redraw(moving=self.view != ISO)

    def change_pov(self):
        self.zoom, self.centre = 1.0, None
        self.zoom_scale.set(0)
        self.update_sliders()
        self.redraw()

    def fit(self):
        self.camera, self.zoom, self.centre = render.Camera(), 1.0, None
        self.zoom_scale.set(0)
        self.redraw()

    def slide_zoom(self, value):
        zoom = 30 ** (float(value) / 100)
        if not math.isclose(zoom, self.zoom):           # moved by hand, not by set()
            self.zoom, self.centre = zoom, self.centre if zoom > 1 else None
            self.redraw()

    # ------------------------------------------------------------ mouse

    def press(self, event):
        self.mouse, self.moved = (event.x, event.y), False
        if event.num == 1 and self.view == SLICE:
            self.drag(event)

    def _travel(self, event):
        dx, dy = event.x - self.mouse[0], event.y - self.mouse[1]
        self.moved = self.moved or abs(dx) + abs(dy) > 3
        if self.moved:
            self.mouse = event.x, event.y
        return (dx, dy) if self.moved else (0, 0)

    def drag(self, event):
        if not self.mesh:
            return
        if self.view == SLICE:
            if self.mouse[1] < self.sizes()[0][1]:      # not in the plot
                self.at[self.axes()[0]], self.at[self.axes()[1]] = self.cell_at(event.x, event.y, clip=True)
                self.redraw(moving=True)
            self.hover(event)
        else:
            dx, dy = self._travel(event)
            self.camera.azimuth -= 0.4 * dx
            self.camera.elevation = min(max(self.camera.elevation + 0.4 * dy, -90), 90)
            self.redraw(moving=True)

    def pan(self, event):
        dx, dy = self._travel(event)
        if not self.mesh or not self.moved:
            return
        if self.view == SLICE:
            frame = self.frame(self.sizes()[0])
            self.centre = frame.u - dx / frame.per_cm, frame.v + dy / frame.per_cm
        else:
            size = min(self.canvas.winfo_width(), self.canvas.winfo_height())
            self.camera.dx = min(max(self.camera.dx + dx / size, -50), 50)
            self.camera.dy = min(max(self.camera.dy + dy / size, -50), 50)
        self.redraw(moving=True)

    def wheel(self, event, turns):
        if not self.mesh:
            return
        if self.view == SLICE:
            size = self.sizes()[0]
            u, v = self.frame(size).to_mesh(event.x, event.y)
            self.zoom = min(max(self.zoom * 1.2 ** turns, 1), 30)
            x, y = self.frame(size).to_mesh(event.x, event.y)       # keep the same point under the mouse
            frame = self.frame(size)
            self.centre = (frame.u + u - x, frame.v + v - y) if self.zoom > 1 else None
            self.zoom_scale.set(100 * math.log(self.zoom, 30))
        else:
            self.camera.zoom = min(max(self.camera.zoom * 1.1 ** turns, 0.05), 50)
        self.redraw(moving=True)

    def cell_at(self, x, y, clip=False):
        """The cell of the slice under a screen position, or None outside of it."""
        found = []
        for axis, at in zip(self.axes(), self.frame(self.sizes()[0]).to_mesh(x, y)):
            edges = self.mesh.edges[axis]
            i = int(np.searchsorted(edges, at, side="right")) - 1
            if clip:
                i = min(max(i, 0), len(edges) - 2)
            elif not 0 <= i < len(edges) - 1:
                return None
            found.append(i)
        return found

    def hover(self, event):
        """Writes the position and the value under the mouse in the status bar."""
        if not self.mesh or self.view != SLICE:
            return
        cell = self.cell_at(event.x, event.y) if event.y < self.sizes()[0][1] else None
        if not cell:
            self.status.config(text=HINTS[0])
            return
        where = list(self.at)
        where[self.axes()[0]], where[self.axes()[1]] = cell
        value, error = (a[(self.group, *where)] for a in (self.mesh.values, self.mesh.errors))
        place = "   ".join("{}: [{}, {}]".format(axis, *(number_text(v) for v in e[i:i + 2]))
                           for axis, e, i in zip("XYZ", self.mesh.edges, where))
        self.status.config(text=f"{place}      Value = {number_text(value)}      Rel.Err. = {number_text(error)}")

    def menu(self, event):
        if self.mesh and not self.moved:
            self.popup.tk_popup(event.x_root, event.y_root)

    def save(self):
        path = filedialog.asksaveasfilename(parent=self, defaultextension=".png", filetypes=[("PNG image", "*.png")])
        if path:
            try:
                self.picture((self.canvas.winfo_width(), self.canvas.winfo_height()), self.scale()).save(path, "PNG")
            except Exception as error:
                messagebox.showerror(APP, f"Cannot save the image.\n\n{error}", parent=self)


class Question(tk.Toplevel):
    """Asks whether to open a file: `answer` is True for Open, and False for Cancel, Escape or closing."""

    def __init__(self, parent, text):
        super().__init__(parent)
        self.answer = False
        self.title(APP)
        self.resizable(False, False)
        self.transient(parent)
        frame = ttk.Frame(self, padding=16)
        frame.pack()
        ttk.Label(frame, text="\u26a0", font=("Segoe UI", 26), foreground="#d08000").grid(rowspan=2, padx=(0, 14), sticky="n")
        ttk.Label(frame, text=text, wraplength=360 * render.dpi).grid(row=0, column=1, columnspan=2, sticky="w")
        frame.columnconfigure(1, weight=1)
        for column, name in enumerate(("Open", "Cancel"), 1):
            ttk.Button(frame, text=name, command=lambda name=name: self.close(name == "Open")).grid(
                row=1, column=column, sticky="e", padx=(8, 0), pady=(18, 0))
        self.bind("<Return>", lambda _: self.close(True))
        self.bind("<Escape>", lambda _: self.close(False))
        self.geometry(f"+{parent.winfo_rootx() + parent.winfo_width() // 3}+{parent.winfo_rooty() + parent.winfo_height() // 3}")
        self.wait_visibility()
        self.grab_set()
        self.focus_set()
        self.wait_window()

    def close(self, answer):
        self.answer = answer
        self.destroy()


class Transform(tk.Toplevel):
    """Edits the affine transforms x' = a x + b of one file."""

    def __init__(self, app, slot):
        super().__init__(app)
        self.app, self.slot = app, slot
        self.title(f"XForm {slot} coord.")
        self.resizable(False, False)
        self.transient(app)
        self.wait_visibility()
        self.grab_set()
        self.original = app.selected(slot)
        frame = ttk.Frame(self, padding=8)
        frame.pack()

        top = ttk.LabelFrame(frame, text="X' = a X + b", padding=6)
        top.grid(row=0, column=0, sticky="new")
        self.axis = ttk.Combobox(top, values=list(IDENTITY), state="readonly", width=12)
        self.axis.current(0)
        self.axis.bind("<<ComboboxSelected>>", lambda _: self.show())
        self.axis.grid(row=0, columnspan=2, pady=(0, 4))
        self.entries = {}
        for row, name in enumerate("ab", 1):
            ttk.Label(top, text=f"{name} = ").grid(row=row, column=0)
            self.entries[name] = entry = ttk.Entry(top, width=14)
            entry.grid(row=row, column=1, pady=1)
            entry.bind("<Return>", lambda _: self.apply())

        helper = ttk.LabelFrame(frame, text="Helper", padding=6)
        helper.grid(row=1, column=0, sticky="new", pady=6)
        self.olds, self.news = [], []
        for column, (title, entries) in enumerate((("X", self.olds), ("X'", self.news))):
            ttk.Label(helper, text=title).grid(row=0, column=column)
            for row in (1, 2):
                entries.append(ttk.Entry(helper, width=11))
                entries[-1].grid(row=row, column=column, padx=1, pady=1)
        ttk.Button(helper, text="Compute a and b", command=self.compute).grid(row=3, columnspan=2, pady=(4, 0))

        self.table = ttk.Treeview(frame, columns=("old", "new"), show="headings", height=14)
        for column, title in (("old", "X"), ("new", "X'")):
            self.table.heading(column, text=title)
            self.table.column(column, width=round(110 * render.dpi), anchor="e")
        self.table.grid(row=0, column=1, rowspan=2, padx=(8, 0), sticky="ns")
        ttk.Button(frame, text="Apply", command=self.apply).grid(row=2, column=0, sticky="ew")
        ttk.Button(frame, text="Close", command=self.destroy).grid(row=2, column=1, sticky="e")
        self.show()

    def positions(self):
        """What the transform applies to: the cell edges, the energies or the range of values."""
        axis = self.axis.get()
        if axis == "Energy":
            return sorted({e for g in self.original.groups if not isinstance(g, str) for e in g})
        if axis == "Value":
            return [np.nanmin(self.original.values), np.nanmax(self.original.values)]
        return self.original.edges["XYZ".index(axis)]

    def show(self):
        a, b = self.app.factors[self.slot][self.axis.get()]
        positions = self.positions()
        texts = {self.entries["a"]: a, self.entries["b"]: b}
        if len(positions):
            texts.update({self.olds[0]: positions[0], self.olds[1]: positions[-1],
                          self.news[0]: a * positions[0] + b, self.news[1]: a * positions[-1] + b})
        for entry, value in texts.items():
            entry.delete(0, "end")
            entry.insert(0, f"{value:.10g}")
        self.table.delete(*self.table.get_children())
        for x in positions:
            self.table.insert("", "end", values=(number_text(x), number_text(a * x + b)))

    def numbers(self, *entries):
        try:
            found = [float(entry.get()) for entry in entries]
            if all(abs(v) < 1e150 for v in found):
                return found
        except ValueError:
            pass
        messagebox.showerror(APP, "Please enter numbers.", parent=self)

    def apply(self):
        found = self.numbers(self.entries["a"], self.entries["b"])
        if not found:
            return
        if found[0] == 0:
            messagebox.showerror(APP, "a cannot be 0.", parent=self)
            return
        factors = {**self.app.factors[self.slot], self.axis.get(): tuple(found)}
        try:
            mesh.transform(self.original, factors)
        except ValueError as error:
            messagebox.showerror(APP, str(error), parent=self)
            return
        self.app.factors[self.slot] = factors
        self.show()
        self.app.show_tally()

    def compute(self):
        found = self.numbers(*self.olds, *self.news)
        if not found:
            return
        x1, x2, y1, y2 = found
        if x1 == x2 or y1 == y2:
            messagebox.showerror(APP, "The two rows must have different values.", parent=self)
            return
        a = (y2 - y1) / (x2 - x1)
        for name, value in (("a", a), ("b", y1 - a * x1)):
            self.entries[name].delete(0, "end")
            self.entries[name].insert(0, f"{value:.10g}")
        self.apply()


if __name__ == "__main__":
    if sys.platform == "win32":
        import ctypes
        ctypes.windll.shcore.SetProcessDpiAwareness(1)  # sharp text on scaled displays
    App(sys.argv[1:3]).mainloop()
