# Readex Pro (SIL Open Font License 1.1)

Source: https://github.com/google/fonts/tree/main/ofl/readexpro
Original variable font: ReadexPro[HEXP,wght].ttf
SHA-256 of original: 268bba7e1e8f3b14d798b3fb0e40ebaa3fc39308c9ac0020e2faf6df181cc30e

The three static TrueType instances are generated with fontTools 4.61.1,
with HEXP=0 and wght=400, 600, 700. They retain the Readex Pro font
names and original license. The reserved name is “RevReading Lexend”,
which is not used by these instances.

Reproduction (for each weight; use the corresponding output name):
```sh
fonttools varLib.instancer 'ReadexPro[HEXP,wght].ttf' HEXP=0 wght=400 --update-name-table -o ReadexPro-Regular.ttf
```

All files are redistributable under ReadexPro-OFL.txt; no system font
installation or network access is required during PCasa builds/use.
