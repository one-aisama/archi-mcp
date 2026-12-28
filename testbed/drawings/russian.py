"""Twins of the sample drawings with their words in Russian, and a title block that only Russian drawings have.

The reader takes drawings in both languages. This file and the drawings it writes hold Russian words on purpose: they are what
is being read. `make.py` writes these files with the others.
"""

import written
from make import box, line, mtext, text, wall, write
from written import para

WORDS = {
    "D-2 900x2100": "ДГ 21-9", "opening h = 2070": "h проема - 2070 (от пола)", "DN 50": "Ду 50",
    "h = 300 (socket)": "h-300 (розетка)", "W-3.5": "ОК-3.5", "1400x1500": "1400х1500", "W-3": "OK-3", "W-4": "ОК-4",
    "W-5": "ОК-5", "1500x1400": "1500х1400", "D-7": "Д-7",
    "Window 1200x1500(h), sill 900": "Окно 1200х1500(h), низ 900", "W-1": "ОК-1", "D-2": "Д-2", "8.93": "8,93",
    "Concrete": "Монолит", r"Room\Pnum-\Pber": r"Номер\Pпоме-\Pщения", "Name": "Наименование",
    r"Area,\Pm2": r"Площадь,\Pм2", r"Room\Ptype": r"Кат.\Pпом.", "Kitchen": "Кухня", "8.9": "8,9",
    "Living room": "Гостиная", "13.9": "13,9", "Total": "Итого", "22.8": "22,8",
    "Room schedule": "Экспликация помещений", "Mark": "Поз.", "Model": "Обозначение", "Description": "Наименование",
    "Qty": "Кол.", r"Mass\Pof one, kg": r"Масса\Pед., кг", r"Re-\Pmarks": r"Приме-\Pчание", "Windows": "Окна",
    "Doors": "Двери", "EN 14351-1": "ГОСТ 30674-99", "Casement 1400x1500": "ОП В2 1500-1400",
    "EN 14351-2": "ГОСТ 475-2016", "Door leaf 900x2100": "ДГ 21-9", "Door 800x2000(h)": "Дверь 800х2000(h)",
    "Schedule of doors and windows": "Спецификация элементов заполнения проёмов",
    r"Name or number\Pof the room": r"Наименование или номер\Pпомещения",
    "Finish of the room": "Вид отделки элементов интерьеров", "Remarks": "Примечание", "Ceiling": "Потолок",
    "Walls": "Стены", "Paint": "Окраска ВД", "Tiles": "Плитка", "30.1": "30,1", "12.7": "12,7", "Wallpaper": "Обои",
    "36.2": "36,2", "Finish schedule": "Ведомость отделки помещений", "Sheet": "Лист", "Title": "Наименование",
    "General notes": "Общие данные", "Level 1 plan. Room schedule.": "План 1 этажа. Экспликация помещений.",
    "Finishes": "Ведомость отделки", "Section 1-1": "Разрез 1-1", "Rev. 1": "Изм. 1",
    "List of drawings": "Ведомость рабочих чертежей", "D-1": "Д-1", "A": "А", "B": "Б",
    "Level 2 plan at +3.300": "План 2 этажа на отм. +3,300", "-0.450": "-0,450", "%%p0.000": "%%p0,000",
    "+0.900": "+0,900", "+2.400": "+2,400", "+3.300": "+3,300", "+6.600": "+6,600", "Elevation 1-2": "Фасад 1-2",
    "Section 2-2": "Разрез 2-2", "0.000": "0,000", "+3.000": "+3,000", "+6.000": "+6,000",
    "Legend:": "Условные обозначения:", "- Aerated block wall, δ=300": "- Кладка из газоблока D500, δ=300",
    "- Brick partition 120 mm": "- Перегородка из кирпича 120 мм", "- Concrete column": "- Колонна монолитная",
    "- Fire door": "- Дверь противопожарная", "Wall with a ribbon window": "Стена с ленточным окном",
    "Partition of slabs": "Перегородка из плит",
}


def russian(entities):
    """The same objects at the same places: only the words change, the names of layers do not."""
    out = []
    for entity in entities:
        lines = entity.split("\n")
        out.append("\n".join(WORDS.get(value, value) if i % 2 and lines[i - 1] == "1" else value for i, value in enumerate(lines)))
    return out


def old_russian():
    """The wall in an old cp1251 file with names of layers in Russian, escaped Kazakh letters and formatted MTEXT."""
    out = [e for e in wall() if "W-1" not in e]
    for name, own in (("Walls", "Стены"), ("Windows", "Окна"), ("Dimensions", "Размеры")):
        out = [e.replace(f"\n8\n{name}\n", f"\n8\n{own}\n") for e in out]
    out.append(mtext("Окна", (2500, 250), r"{\fArial|b0|i0;\H2x;ОК-1}\P"))
    out.append(text("Подписи", (100, 900), r"\U+049A\U+0430\U+0431 %%c100 Стена"))
    return out


def stamp(layer, corner, k=100, **graphs):
    """Form 3 of GOST R 21.101, 185 x 55 mm, with its lower right corner at the point."""
    left, low = corner[0] - 185 * k, corner[1]
    out = []

    def cell(x0, y0, x1, y1, words="", height=2.5):
        a, b = (left + x0 * k, low + y0 * k), (left + x1 * k, low + y1 * k)
        out.append(box(layer, a, b))
        if words:
            out.append(para(layer, ((a[0] + b[0]) / 2, (a[1] + b[1]) / 2), words, height * k))

    for i, row in enumerate((("1", "-", "Зам.", "12-24", "", "11.24"), ("",) * 6, ("",) * 6, ("",) * 6, ("Изм.", "Кол.уч", "Лист", "№док.", "Подп.", "Дата"))):
        for x0, x1, words in zip((0, 10, 20, 30, 40, 55), (10, 20, 30, 40, 55, 65), row):
            cell(x0, 50 - 5 * i, x1, 55 - 5 * i, words, 2)
    for i, (role, name, date) in enumerate(graphs["people"]):
        for x0, x1, words in zip((0, 20, 40, 55), (20, 40, 55, 65), (role, name, "", date)):
            cell(x0, 25 - 5 * i, x1, 30 - 5 * i, words)
    cell(65, 45, 185, 55, graphs["code"], 5)
    cell(65, 30, 185, 45, graphs["object"], 3.5)
    cell(65, 15, 135, 30, graphs["building"])
    cell(65, 0, 135, 15, graphs["images"])
    for x0, x1, name, value in ((135, 150, "Стадия", graphs["stage"]), (150, 165, "Лист", graphs["number"]), (165, 185, "Листов", graphs["count"])):
        cell(x0, 25, x1, 30, name)
        cell(x0, 15, x1, 25, value)
    cell(135, 0, 185, 15, graphs["organisation"])
    return out


def tables():
    """The same tables, the sheet and the paper with their title blocks."""
    plan, sheet = (russian(part) for part in written.tables())
    people = (("Разраб.", "Петрова", "12.24"), ("Проверил", "Сидоров", "12.24"), ("ГИП", "Иванов", "12.24"), ("", "", ""), ("Н.контр.", "Ким", ""), ("", "", ""))
    low = -50000
    plan += stamp("Title block", (41500, low + 500), code="12-24-АР", object=r"Жилой дом по ул. Примерной, 1\Pв г. Энске", building="Корпус 2", images="План 1 этажа. М 1:100", stage="Р", number="5", count="24", organisation="ТОО «Пример»", people=people)
    sheet += stamp("0", (205, 5), k=1, code="12-24-АР", object="Жилой дом", building="Корпус 2", images="Общие данные", stage="Р", number="1", count="24", organisation="ТОО «Пример»", people=people)
    return plan, sheet


def main():
    write("wall_cp1251.dxf", old_russian(), version="AC1015", encoding="cp1251")
    for name in ("marks", "section", "row", "frame"):
        write(f"russian_{name}.dxf", russian(getattr(written, name)()))
    written.write_tables("russian_tables.dxf", *tables())
