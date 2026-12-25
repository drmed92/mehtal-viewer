"""Starts the programs on Windows, opens the demo file and every view, and saves screenshots. Then opens a
large file, answers "Cancel" and closes the program.

Fails if a program does not start, stops, does not ask or does not end, or if a view does not open.
"""
import ctypes
import gzip
import os
import subprocess
import sys
import time

from PIL import ImageChops, ImageGrab

user32 = ctypes.windll.user32
user32.SetProcessDPIAware()
TABS = (342, 392, 445, 510)                             # across, on the row of tabs, in both programs
PICTURE = (350, 100, 700, 500)                          # a part of the window that every view fills
APP = "Mehtal Viewer"


def windows(ending):
    """The visible windows with a title that ends this way, the largest first."""
    found = {}

    def look(window, _):
        window, text, place = ctypes.c_void_p(window), ctypes.create_unicode_buffer(300), (ctypes.c_long * 4)()
        user32.GetWindowTextW(window, text, 300)
        if user32.IsWindowVisible(window) and text.value.endswith(ending):
            user32.GetWindowRect(window, place)
            found[window.value] = (place[2] - place[0]) * (place[3] - place[1])
        return True

    user32.EnumWindows(ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)(look), 0)
    return [ctypes.c_void_p(window) for window in sorted(found, key=found.get, reverse=True)]


def wait_for(condition, problem):
    started = time.time()
    while not condition():
        check(time.time() - started < 60, problem)
        time.sleep(0.2)
    return time.time() - started


def click(x, y):
    user32.SetCursorPos(x, y)
    for button in (2, 4):                               # left button down, up
        user32.mouse_event(button, 0, 0, 0, 0)


def to_front(window):
    """Puts the window in the top left corner, in front of all others, and returns its rectangle."""
    user32.SetWindowPos(window, ctypes.c_void_p(-1), 0, 0, 0, 0, 1)
    place = (ctypes.c_long * 4)()
    user32.GetWindowRect(window, place)
    return tuple(place)


def check(good, problem):
    if not good:
        subprocess.run(["powershell", "Get-WinEvent -LogName Application -MaxEvents 20 | Where-Object LevelDisplayName -eq Error"
                        " | Select-Object -First 2 | Format-List Message"])
        ImageGrab.grab().save("screenshots/problem.png")
        sys.exit(problem)


if __name__ == "__main__":
    os.makedirs("screenshots", exist_ok=True)
    with gzip.open("large.gz", "wb", 1) as f:           # a small file that holds 310 MB of text
        f.write(b"\n" * 310_000_000)
    for program in sys.argv[1:]:
        name = os.path.splitext(os.path.basename(program))[0]
        process = subprocess.Popen([program, os.path.abspath("samples/demo_core.meshtal.gz")])
        took = wait_for(lambda: windows("- " + APP), f"{name} did not start")       # the title shows the file, once open
        print(f"{name}: ready in {took:.1f} s", flush=True)
        place = to_front(windows(APP)[0])
        before = None
        for view, x in enumerate(TABS, 1):
            click(x, 50)
            time.sleep(2)
            picture = ImageGrab.grab(place)
            picture.save(f"screenshots/{name}_{view}.png")
            check(process.poll() is None, f"{name} stopped")
            picture = picture.crop(PICTURE)
            check(not before or ImageChops.difference(before, picture).getbbox(), f"{name}: view {view} did not open")
            before = picture
        subprocess.run(["taskkill", "/F", "/T", "/PID", str(process.pid)], check=True)

        process = subprocess.Popen([program, "large.gz"])
        wait_for(lambda: len(windows(APP)) == 2, f"{name} did not ask about a large file")
        to_front(windows(APP)[0])
        ImageGrab.grab(place).save(f"screenshots/{name}_large.png")
        for left in (1, 0):                             # closes the question, then the program
            user32.PostMessageW(windows(APP)[-1], 0x10, None, None)
            wait_for(lambda: len(windows(APP)) == left, f"{name} did not close")
        check(process.wait(20) == 0, f"{name} ended with an error")
