from pathlib import Path

stage = Path(defines["stage"])
files = [str(stage / "Rewind Cat.app")]
symlinks = {"Applications": "/Applications"}
background = str(stage / "install.png")
icon = str(stage / "Rewind Cat.app/Contents/Resources/Reelback.icns")
window_rect = ((160, 160), (600, 340))
icon_locations = {"Rewind Cat.app": (146, 166), "Applications": (454, 166)}
icon_size = 108
text_size = 14
format = "UDZO"
