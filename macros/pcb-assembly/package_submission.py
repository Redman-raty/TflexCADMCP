"""Merge finished PDF drawings and bundle a submission while preserving CAD paths."""

import argparse
from io import BytesIO
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

from pypdf import PdfReader, PdfWriter
from pypdf.errors import PdfReadError


MODEL_DIR = "3D-сборка"
DRAWING_DIR = "Документация"
VISUAL_DIR = "Визуализация"
DESCRIPTION = "Описание_работы.txt"
COMBINED = "Все чертежи.pdf"
BACKUP_SUFFIXES = {".bak", ".tmp", ".grs~", ".grb~"}


def files_below(folder):
    if not folder.is_dir():
        raise ValueError(f"Отсутствует папка {folder}")
    return sorted(
        (path for path in folder.rglob("*")
         if path.is_file() and path.suffix.casefold() not in BACKUP_SUFFIXES),
        key=lambda path: str(path).casefold(),
    )


def merged_pdf(paths):
    output = BytesIO()
    writer = PdfWriter()
    for path in paths:
        reader = PdfReader(path)
        if reader.is_encrypted or not reader.pages:
            raise ValueError(f"PDF должен содержать страницы без пароля: {path}")
        writer.append(reader, outline_item=path.stem, import_outline=False)
    writer.write(output)
    return output.getvalue()


def package(root, destination):
    models = files_below(root / MODEL_DIR)
    drawings = [path for path in files_below(root / DRAWING_DIR) if path.name.casefold() != COMBINED.casefold()]
    visuals = files_below(root / VISUAL_DIR)
    description = root / DESCRIPTION
    if not any(path.suffix.casefold() == ".grs" for path in models):
        raise ValueError("В папке 3D-сборка должны быть редактируемые GRS.")
    if not description.is_file() or not description.stat().st_size:
        raise ValueError(f"Заполните {description.name}.")
    if sum(path.suffix.casefold() in {".png", ".jpg", ".jpeg", ".bmp", ".webp"} for path in visuals) < 2:
        raise ValueError("Сохраните изображения изделия в сборе и со снятой крышкой либо в разнесённом виде.")
    by_name = {path.with_suffix("").as_posix().casefold(): path
               for path in drawings if path.suffix.casefold() == ".pdf"}
    sheets = [path for path in drawings if path.suffix.casefold() in {".grs", ".grb"}]
    if not sheets:
        raise ValueError("В папке Документация должны быть редактируемые чертежи.")
    missing = [path.relative_to(root) for path in sheets
               if path.with_suffix("").as_posix().casefold() not in by_name]
    if missing:
        raise ValueError("Отсутствуют отдельные PDF для: " + ", ".join(map(str, missing)))
    combined = merged_pdf(by_name.values())
    with ZipFile(destination, "x", ZIP_DEFLATED) as archive:
        for path in models + drawings + visuals + [description]:
            archive.write(path, path.relative_to(root).as_posix())
        archive.writestr(f"{DRAWING_DIR}/{COMBINED}", combined)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", type=Path, help="Папка оформленного проекта")
    parser.add_argument("zip", type=Path, help="Путь к новому ZIP вне папки проекта")
    args = parser.parse_args()
    root = args.project.resolve()
    destination = args.zip.resolve()
    if destination.is_relative_to(root) or destination.suffix.lower() != ".zip":
        parser.error("Укажите путь к новому .zip вне папки проекта.")
    try:
        package(root, destination)
    except (OSError, ValueError, PdfReadError) as error:
        parser.exit(1, f"{error}\n")
    print(destination)


if __name__ == "__main__":
    main()
