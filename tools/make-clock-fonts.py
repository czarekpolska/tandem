"""Kroje zegara na ekranie blokady telefonu (okno na PC): z krojów zmiennych robi małe pliki z samymi cyframi, po jednym na grubość.
Źródło: https://github.com/google/fonts (Inter, Nunito, Source Serif 4, Oswald – licencja SIL OFL 1.1, treść w Assets/Clock/OFL.txt).
Użycie: python tools/make-clock-fonts.py <folder z inter.ttf, nunito.ttf, serif.ttf, oswald.ttf i OFL-*.txt>"""
import os, sys
from fontTools.ttLib import TTFont
from fontTools.varLib import instancer
from fontTools import subset

src = os.path.abspath(sys.argv[1])
out = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'windows', 'Tandem.Windows', 'Assets', 'Clock')
LATIN = ''.join(chr(c) for c in list(range(0x20, 0x7F)) + list(range(0xA0, 0x180))) + '–—‘’“”„…•'


def make(name, axes, text, target):
    font = instancer.instantiateVariableFont(TTFont(os.path.join(src, name + '.ttf')), axes, inplace=True)
    options = subset.Options(layout_features=['kern'], name_IDs=[1, 2, 4, 6], notdef_outline=False, hinting=False)
    tool = subset.Subsetter(options)
    tool.populate(text=text)
    tool.subset(font)
    if target.startswith('ui-'):  # krój napisów: własna nazwa, żeby nie mylił się z Interem zainstalowanym w Windowsie
        for record in font['name'].names:
            if record.nameID in (1, 4, 6): record.string = 'TandemInter' + target[3:]
            if record.nameID == 2: record.string = 'Regular'
        font['OS/2'].usWeightClass = 400
        font['OS/2'].fsSelection = 0x40
        font['head'].macStyle = 0
    font.save(os.path.join(out, target + '.ttf'))


for name, extra, heaviest in (('inter', {'opsz': 32}, 900), ('nunito', {}, 900), ('serif', {'opsz': 60}, 900), ('oswald', {}, 700)):
    for weight in range(200, heaviest + 1, 100):
        make(name, {**extra, 'wght': weight}, '0123456789:', f'{name}-{weight}')
for weight in (500, 600):
    make('inter', {'opsz': 14, 'wght': weight}, LATIN, f'ui-{weight}')
with open(os.path.join(out, 'OFL.txt'), 'w', encoding='utf-8', newline='\n') as f:
    for i, name in enumerate(('inter', 'nunito', 'serif', 'oswald')):
        text = open(os.path.join(src, f'OFL-{name}.txt'), encoding='utf-8').read().strip()
        head, body = text.split('\n', 1)
        f.write(head + '\n' + ('' if i < 3 else body.strip() + '\n'))
print(sum(os.path.getsize(os.path.join(out, x)) for x in os.listdir(out)) // 1024, 'KB', len(os.listdir(out)), 'plików')
