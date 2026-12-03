#!/usr/bin/env python3
"""Иконка EliteRec: корона и волна из docs/brand/eliterec-mark.png на подложке как у EliteSIP.

Подложка — скруглённый квадрат с видимыми полями как у EliteSIP и вертикальным градиентом
#36363F → #16161E (сняты с иконки EliteSIP). Корона — золото с градиентом сверху вниз;
волна под короной двухцветная, как в главном окне: левая половина золотая (Вы),
правая голубая (Система), центральная капсула разделена по оси.
Пишет src/EliteRec.App/Assets/eliterec.png (512) и docs/brand/eliterec-<размер>.png.
Значки трея — только волна: двухцветная вне записи, красная в записи, жёлтая на паузе или
при предупреждении: Assets/tray-idle.png, tray-recording.png, tray-attention.png.
"""
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
S = 1024  # рисуем вдвое крупнее и уменьшаем — ровные края
GOLD = ((232, 196, 112), (184, 140, 58))
BLUE = ((170, 205, 245), (95, 145, 205))
CONTENT_WIDTH = .74  # доля ширины иконки, которую занимает знак
# Поля подложки в пикселях при альфе >= 128, измерены по PNG EliteSIP.
ICON_INSETS = {16: 0, 32: 0, 48: 1, 64: 1, 128: 2, 256: 3, 512: 6}
TRAY_SIZE = 64
# Видимый знак EliteSIP на его холсте 64×64.
TRAY_TOP, TRAY_BOTTOM = 3, 61


def gradient(size, top, bottom):
    column = Image.new("RGB", (1, size[1]))
    for y in range(size[1]):
        k = y / (size[1] - 1)
        column.putpixel((0, y), tuple(round(a + (b - a) * k) for a, b in zip(top, bottom)))
    return column.resize(size)


def main():
    mark = Image.open(ROOT / "docs/brand/eliterec-mark.png").convert("RGB")
    # Маска знака: насколько пиксель золотой относительно почти чёрного фона.
    mask = mark.getchannel("R").point(lambda r: max(0, min(255, (r - 14) * 255 // 200)))
    box = mask.point(lambda a: 255 if a > 40 else 0).getbbox()
    mask = mask.crop(box)
    w = round(S * CONTENT_WIDTH)
    h = round(mask.height * w / mask.width)
    mask = mask.resize((w, h), Image.LANCZOS)

    # Волна — нижняя часть знака между остриями короны; правее оси — голубая.
    scale = w / (box[2] - box[0])
    wave_top = round((755 - box[1]) * scale)
    wave_left, wave_right = round((350 - box[0]) * scale), round((899 - box[0]) * scale)
    axis = round((627 - box[0]) * scale)
    blue = Image.new("L", (w, h), 0)
    # Правая нога короны спускается до y≈815 правее x≈840 — крайнюю капсулу берём ниже неё.
    leg, low = round((840 - box[0]) * scale), round((870 - box[1]) * scale)
    ImageDraw.Draw(blue).rectangle((axis, wave_top, leg, h), fill=255)
    ImageDraw.Draw(blue).rectangle((leg, low, wave_right, h), fill=255)
    blue_mask = Image.composite(mask, Image.new("L", (w, h), 0), blue)

    x, y = (S - w) // 2, (S - h) // 2 + round(S * .01)
    mark_layer = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    mark_layer.paste(gradient((w, h), *GOLD), (x, y), mask)
    mark_layer.paste(gradient((w, h), *BLUE).crop((0, wave_top, w, h)),
                     (x, y + wave_top), blue_mask.crop((0, wave_top, w, h)))
    assert wave_left < axis < wave_right

    for size, margin in ICON_INSETS.items():
        icon = Image.new("RGBA", (S, S), (0, 0, 0, 0))
        plate = Image.new("L", (S, S), 0)
        inset = round(S * margin / size)
        ImageDraw.Draw(plate).rounded_rectangle((inset, inset, S - inset - 1, S - inset - 1),
                                               radius=round(S * 96 / 512), fill=255)
        icon.paste(gradient((S, S), (54, 54, 63), (22, 22, 30)), (0, 0), plate)
        icon.alpha_composite(mark_layer)
        icon = icon.resize((size, size), Image.Resampling.LANCZOS)
        icon.save(ROOT / f"docs/brand/eliterec-{size}.png")
        if size == 512:
            icon.save(ROOT / "src/EliteRec.App/Assets/eliterec.png")

    # Трей — только волна из-под короны на прозрачном фоне: вне записи двухцветная, как в окне,
    # в записи красная, на паузе или при предупреждении жёлтая.
    bars = Image.new("L", (w, h), 0)
    left_leg = round((412 - box[0]) * scale)  # левая нога короны — зеркально правой
    ImageDraw.Draw(bars).rectangle((left_leg, wave_top, leg, h), fill=255)
    ImageDraw.Draw(bars).rectangle((wave_left, low, left_leg, h), fill=255)
    ImageDraw.Draw(bars).rectangle((leg, low, wave_right, h), fill=255)
    bars = Image.composite(mask, Image.new("L", (w, h), 0), bars)
    box = bars.getbbox()
    def tray(fill_left, fill_right):
        canvas = Image.new("RGBA", (w, h), (0, 0, 0, 0))
        canvas.paste(Image.new("RGBA", (w, h), fill_left + (255,)), (0, 0), Image.composite(bars, Image.new("L", (w, h), 0), Image.eval(blue, lambda v: 255 - v)))
        canvas.paste(Image.new("RGBA", (w, h), fill_right + (255,)), (0, 0), blue_mask)
        icon = Image.new("RGBA", (TRAY_SIZE, TRAY_SIZE), (0, 0, 0, 0))
        wave = canvas.crop(box).resize((TRAY_SIZE, TRAY_BOTTOM - TRAY_TOP), Image.Resampling.LANCZOS)
        icon.paste(wave, (0, TRAY_TOP))
        return icon
    tray((222, 186, 100), (127, 176, 232)).save(ROOT / "src/EliteRec.App/Assets/tray-idle.png")
    tray((224, 90, 71), (224, 90, 71)).save(ROOT / "src/EliteRec.App/Assets/tray-recording.png")
    tray((240, 212, 138), (240, 212, 138)).save(ROOT / "src/EliteRec.App/Assets/tray-attention.png")


if __name__ == "__main__":
    main()
