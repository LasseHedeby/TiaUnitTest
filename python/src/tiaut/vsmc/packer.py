"""VSMC (.vsmc.zip) packaging, validation, and SHA-256 hashing utilities."""

from __future__ import annotations

import hashlib
import zipfile
from pathlib import Path


def sha256_file(path: Path) -> str:
    """Compute lowercase hex SHA-256 digest of a file."""
    hasher = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            hasher.update(chunk)
    return hasher.hexdigest()


def validate_vsmc_zip(zip_path: Path) -> int:
    """Validate zip archive integrity and ensure no zip-slip path traversal exists.

    Returns the number of entries in the archive.
    """
    if not zip_path.is_file():
        raise FileNotFoundError(f"VSMC archive not found: {zip_path}")

    with zipfile.ZipFile(zip_path, "r") as zf:
        infos = zf.infolist()
        if not infos:
            raise ValueError(f"VSMC archive is empty: {zip_path}")
        for info in infos:
            normalized = Path(info.filename)
            if normalized.is_absolute() or ".." in normalized.parts:
                raise ValueError(
                    f"Unsafe path entry '{info.filename}' detected in VSMC archive {zip_path}."
                )
        return len(infos)


def pack_vsmc_directory(
    source_dir: Path,
    output_zip: Path,
    *,
    require_simatic_s7s: bool = True,
) -> tuple[Path, str, int]:
    """Pack a PLCSIM Advanced Virtual SIMATIC Memory Card folder into a deterministic .vsmc.zip.

    Returns (output_zip_path, sha256, file_count).
    """
    src = source_dir.resolve()
    if not src.is_dir():
        raise NotADirectoryError(f"Source VSMC path is not a directory: {src}")

    if require_simatic_s7s and not (src / "SIMATIC.S7S").exists():
        # Also allow packing a parent directory that contains a single instance folder with SIMATIC.S7S
        has_nested = any((p / "SIMATIC.S7S").exists() for p in src.iterdir() if p.is_dir())
        if not has_nested:
            raise ValueError(
                f"Directory '{src}' does not contain a 'SIMATIC.S7S' folder. "
                "Point to a PLCSIM Advanced Virtual SIMATIC Memory Card folder, "
                "or pass --allow-mock for synthetic test archives."
            )

    files = sorted(p for p in src.rglob("*") if p.is_file())
    if not files:
        raise ValueError(f"Source directory '{src}' contains no files.")

    output_zip.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(output_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for file_path in files:
            rel = file_path.relative_to(src).as_posix()
            # Deterministic zip metadata so identical VSMC contents yield identical SHA-256
            zi = zipfile.ZipInfo(filename=rel, date_time=(2026, 1, 1, 0, 0, 0))
            zi.compress_type = zipfile.ZIP_DEFLATED
            zf.writestr(zi, file_path.read_bytes())

    digest = sha256_file(output_zip)
    return output_zip, digest, len(files)
