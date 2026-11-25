"""Build the small, static UI fonts from the pinned Google Fonts Noto Sans SC.

Source (provide the downloaded file as the first argument):
https://github.com/google/fonts/tree/2894aab31764f10f29c421bdfd2340d3b382d384/ofl/notosanssc
Regeneration uses fontTools 4.59.2 and ttfautohint-py 0.6.1.
The Windows build uses the checked-in fonts.
"""

import argparse
from hashlib import sha256
from io import BytesIO
from pathlib import Path

from fontTools import subset
from fontTools.ttLib import TTFont
from fontTools.varLib.instancer import instantiateVariableFont
from ttfautohint import ttfautohint


ASSETS = Path(__file__).resolve().parent
SOURCE_HASH = "a3041811a78c361b1de50f953c805e0244951c21c5bd412f7232ef0d899af0da"
FAMILY = "Router Firmware Sans"


def build_fonts(source):
    if sha256(source.read_bytes()).hexdigest() != SOURCE_HASH:
        raise ValueError("The input differs from the pinned Noto Sans SC font.")
    output = ASSETS / "fonts"
    license_text = (output / "OFL.txt").read_text(encoding="utf-8")
    inputs = list(ASSETS.parent.glob("*.cs")) + list(ASSETS.parent.glob("*.xaml"))
    inputs.append(ASSETS.parents[1] / "web/catalog.json")
    characters = set(range(0x20, 0x100)) | set(range(0x3000, 0x3040)) | set(range(0xff00, 0xffef))
    for entry in inputs:
        characters.update(ord(char) for char in entry.read_text(encoding="utf-8") if char.isprintable())

    for weight, style in ((450, "Regular"), (600, "SemiBold")):
        options = subset.Options()
        options.name_IDs = ["*"]
        options.recalc_timestamp = False
        with TTFont(source, recalcTimestamp=False) as font:
            selection = subset.Subsetter(options=options)
            selection.populate(unicodes=sorted(characters))
            selection.subset(font)
            font = instantiateVariableFont(font, {"wght": weight}, inplace=True)
            if style == "Regular":
                # Keep the normal WPF face match while using slightly fuller outlines.
                font["OS/2"].usWeightClass = 400
                del font["STAT"]
            full = FAMILY if style == "Regular" else FAMILY + " " + style
            postscript = FAMILY.replace(" ", "") + "-" + style
            labels = {1: full, 2: "Regular", 3: postscript, 4: full, 6: postscript,
                      13: license_text, 16: FAMILY, 17: style}
            for key, value in labels.items():
                font["name"].removeNames(nameID=key)
                font["name"].setName(value, key, 3, 1, 0x409)
            with BytesIO() as static_font:
                font.save(static_font)
                hinted = ttfautohint(in_buffer=static_font.getvalue(), no_info=True,
                                     hinting_range_min=12, hinting_range_max=50, hinting_limit=54)
            (output / (style.lower() + ".ttf")).write_bytes(hinted)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    build_fonts(parser.parse_args().source)
