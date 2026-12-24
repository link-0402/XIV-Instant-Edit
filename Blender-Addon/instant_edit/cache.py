"""Owned cache directories and safe import handoff staging."""

from __future__ import annotations

from pathlib import Path
import json
import os
import shutil
import tempfile
import threading
import time
import uuid
import hashlib
import re
from datetime import datetime, timezone


CACHE_SCHEMA = "instant-edit.cache"
CACHE_VERSION = 1
CACHE_FOLDER = "XIV Instant Edit"
SETTINGS_FILE = "cache-settings.json"
DIAGNOSTICS_RELATIVE_PATH = Path(
    "XIVLauncher", "pluginConfigs", "InstantEdit", "Diagnostics"
)
STALE_SECONDS = 24 * 60 * 60
# Managed backups are kept this many days unless the in-game plugin sends its own setting.
DEFAULT_BACKUP_RETENTION_DAYS = 7
MIN_BACKUP_RETENTION_DAYS = 1
MAX_BACKUP_RETENTION_DAYS = 365
MAX_MODEL_BYTES = 512 * 1024 * 1024
MAX_PREVIEW_BYTES = 1024 * 1024 * 1024
MAX_PREVIEW_FILES = 2048
MAX_DIAGNOSTIC_REPORTS = 100
MAX_DIAGNOSTIC_BYTES = 20 * 1024 * 1024
DIAGNOSTIC_ID_LENGTH = 8
BACKUP_FILE_RE = re.compile(
    r"^.+\.(?:mdl|fbx)\.(?P<stamp>\d{8}T\d{6}\.\d{6}Z)\.bak$", re.IGNORECASE
)
# Top-level entries the add-on or the in-game plugin write into the cache. Keep in
# sync with OwnedRootDirectories/OwnedRootFiles in Dalamud-Plugin/Services/TextureFiles.cs.
# pending-context-revocations.json moved to the config folder in 3.0.0 (see revocation.py);
# it stays listed for caches an older add-on wrote it into.
OWNED_ROOT_DIRECTORIES = frozenset(name.casefold() for name in (
    "imports", "exports", "backups", "texture-edits", "AnimationEdits", "skeleton-library", "Contexts", "painter", "game-exports",
    "texture-backups", "animation-preview", "physics-preview", "mod-backups", "package-imports", "face-libraries", "history-kept", "item-effect-preview",
    "material-preview", "head-tracking-preview", "texture-projects",
))
OWNED_ROOT_FILES = frozenset(name.casefold() for name in (
    "TextureSessions.json", "TextureSessions.json.tmp", "pending-context-revocations.json",
    "library-scans.json", "library-scans.json.tmp",
    "ModBackups.json", "ModBackups.json.tmp", "CompressedTextures.json", "CompressedTextures.json.tmp",
    "History.json", "History.json.tmp",
))
# The second form is a copy the plugin's cache move hasn't checked yet. The third is the
# plugin's save history write cut off. The fourth is a list the plugin couldn't read, set
# aside under a stamped name.
OWNED_ROOT_TEMPORARY_RE = re.compile(
    r"^((\.pending-context-revocations\.json|\.cache-move|History\.json)\.[0-9a-f]{32}\.tmp"
    r"|(ModBackups|CompressedTextures|History)\.json\.unreadable-\d{8}T\d{6})$",
    re.IGNORECASE,
)

_lock = threading.RLock()
_base_directory = Path(tempfile.gettempdir())
_automatic_cleanup = True
_backup_retention_days = DEFAULT_BACKUP_RETENTION_DAYS
_active_jobs: set[Path] = set()


class CacheStagingError(ValueError):
    def __init__(self, stage: str, code: str, cause: str, remedy: str):
        self.stage = stage
        self.code = code
        self.cause = cause
        self.remedy = remedy
        super().__init__(cause)


def valid_backup_retention_days(value) -> bool:
    """Whether a backup retention sent by the plugin is a whole number of days in range."""
    return (isinstance(value, int) and not isinstance(value, bool)
            and MIN_BACKUP_RETENTION_DAYS <= value <= MAX_BACKUP_RETENTION_DAYS)


def configure_cache(base_directory: str | Path, automatic_cleanup: bool,
                    backup_retention_days: int | None = None) -> Path:
    """Update and persist the thread-safe cache configuration without Blender APIs.
    ``backup_retention_days`` is how long the in-game plugin keeps backups (its Settings);
    None keeps the current value, for a plugin that doesn't send it."""
    global _base_directory, _automatic_cleanup, _backup_retention_days
    if backup_retention_days is not None and not valid_backup_retention_days(backup_retention_days):
        raise ValueError("backup retention must be a whole number of days in range")
    base = Path(base_directory or tempfile.gettempdir()).expanduser().resolve()
    if base.exists() and not base.is_dir():
        raise ValueError("cache base path must be a folder")
    with _lock:
        previous_base = _base_directory
        previous_cleanup = _automatic_cleanup
        previous_retention = _backup_retention_days
        _base_directory = base
        _automatic_cleanup = bool(automatic_cleanup)
        if backup_retention_days is not None:
            _backup_retention_days = backup_retention_days
        retention = _backup_retention_days
    try:
        root = ensure_cache_root()
    except Exception:
        # Do not leave the process pointed at a broken directory. Otherwise a
        # later bridge failure can lose its diagnostic report as a secondary
        # effect of a failed preference update.
        with _lock:
            _base_directory = previous_base
            _automatic_cleanup = previous_cleanup
            _backup_retention_days = previous_retention
        raise
    _persist_cache_settings(base, bool(automatic_cleanup), retention)
    return root


def backup_retention_days() -> int:
    """How many days the backup sweep in ``clean_cache`` keeps managed backups."""
    with _lock:
        return _backup_retention_days


def cache_settings_path() -> Path:
    """Return the persistent add-on settings path shared across Blender sessions."""
    return diagnostics_root().parent / SETTINGS_FILE


def restore_cache_configuration() -> bool:
    """Restore the last successfully synchronized cache configuration, if available."""
    try:
        settings = json.loads(cache_settings_path().read_text(encoding="utf-8"))
        if not isinstance(settings, dict):
            return False
        directory = settings.get("cacheDirectory")
        automatic_cleanup = settings.get("automaticCleanup", True)
        retention = settings.get("backupRetentionDays")
        if not isinstance(directory, str) or not directory.strip() or not isinstance(automatic_cleanup, bool):
            return False
        configure_cache(directory, automatic_cleanup,
                        retention if valid_backup_retention_days(retention) else None)
        return True
    except (OSError, UnicodeError, json.JSONDecodeError, TypeError, ValueError):
        return False


def _persist_cache_settings(base: Path, automatic_cleanup: bool, retention_days: int) -> None:
    path = cache_settings_path()
    temporary = path.with_suffix(path.suffix + ".tmp")
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        temporary.write_text(
            json.dumps({
                "cacheDirectory": str(base),
                "automaticCleanup": automatic_cleanup,
                "backupRetentionDays": retention_days,
            }),
            encoding="utf-8",
        )
        temporary.replace(path)
    except OSError:
        try:
            temporary.unlink(missing_ok=True)
        except OSError:
            pass


def automatic_cleanup_enabled() -> bool:
    with _lock:
        return _automatic_cleanup


def cache_base_directory() -> Path:
    with _lock:
        return _base_directory


def cache_root() -> Path:
    with _lock:
        return (_base_directory / CACHE_FOLDER).resolve()


def diagnostics_root() -> Path:
    """Return the per-user directory shared with the XIVLauncher config tree."""
    appdata = os.environ.get("APPDATA")
    base = Path(appdata) if appdata else Path.home() / "AppData" / "Roaming"
    return (base / DIAGNOSTICS_RELATIVE_PATH).resolve()


def ensure_diagnostics_root() -> Path:
    root = diagnostics_root()
    root.mkdir(parents=True, exist_ok=True)
    return root


def _marker_path(root: Path) -> Path:
    return root / ".instant-edit-cache.json"


def _is_owned_root_entry(entry: Path) -> bool:
    if entry.is_symlink() or getattr(entry, "is_junction", lambda: False)():
        return False
    name = entry.name.casefold()
    if entry.is_dir():
        return name in OWNED_ROOT_DIRECTORIES
    return name in OWNED_ROOT_FILES or OWNED_ROOT_TEMPORARY_RE.match(entry.name) is not None


def ensure_cache_root() -> Path:
    root = cache_root()
    root.mkdir(parents=True, exist_ok=True)
    marker = _marker_path(root)
    payload = None
    if marker.exists():
        try:
            payload = json.loads(marker.read_text(encoding="utf-8"))
        except OSError as error:
            raise ValueError("cache folder's marker file is unreadable") from error
        except (UnicodeError, json.JSONDecodeError):
            # Empty or cut off, as a power loss leaves it: written again like a missing one.
            pass
        else:
            if payload != {"schema": CACHE_SCHEMA, "version": CACHE_VERSION}:
                raise ValueError("cache folder's marker file is invalid")
    if payload is None:
        # Temp cleaners delete the marker once it is old, while newer cache files
        # survive. A folder holding only entries this cache creates is still ours.
        if not all(entry == marker or _is_owned_root_entry(entry) for entry in root.iterdir()):
            raise ValueError("cache folder is not empty and has no XIV Instant Edit marker file")
        marker.write_text(
            json.dumps({"schema": CACHE_SCHEMA, "version": CACHE_VERSION}),
            encoding="utf-8",
        )
    for kind in ("imports", "exports", "backups"):
        (root / kind).mkdir(exist_ok=True)
    return root


def _uuid_name(value: str) -> str:
    try:
        parsed = uuid.UUID(value)
    except (ValueError, AttributeError) as error:
        raise ValueError("cache job ID is invalid") from error
    return parsed.hex


def create_job(kind: str, job_id: str | None = None) -> Path:
    if kind not in {"imports", "exports"}:
        raise ValueError("unsupported cache job type")
    name = _uuid_name(job_id or uuid.uuid4().hex)
    parent = ensure_cache_root() / kind
    job = parent / name
    job.mkdir(parents=False, exist_ok=False)
    with _lock:
        _active_jobs.add(job.resolve())
    return job


def _owned_job(path: str | Path, root: Path | None = None) -> Path | None:
    raw_candidate = Path(path)
    if raw_candidate.is_symlink():
        return None
    candidate = raw_candidate.resolve()
    root = cache_root() if root is None else root
    try:
        relative = candidate.relative_to(root)
    except ValueError:
        return None
    if len(relative.parts) != 2 or relative.parts[0] not in {"imports", "exports"}:
        return None
    try:
        _uuid_name(relative.parts[1])
    except ValueError:
        return None
    if not _marker_path(root).is_file() or (root / relative.parts[0]).is_symlink():
        return None
    return candidate


def remove_job(path: str | Path, root: Path | None = None) -> bool:
    job = _owned_job(path, root)
    if job is None or not job.is_dir():
        return False
    with _lock:
        _active_jobs.discard(job)
    shutil.rmtree(job)
    return True


def finish_job(path: str | Path) -> bool:
    """Mark a job inactive and remove it immediately when auto-cleanup is enabled."""
    raw_candidate = Path(path)
    if raw_candidate.is_symlink():
        return False
    candidate = raw_candidate.resolve()
    # The plugin can move the cache folder while a job runs (it posts the folder with every request).
    # The job then lives in the previous folder: it is still finished there, by the same ownership
    # checks against that folder's own marker, instead of staying "active" until Blender restarts.
    root = cache_root()
    job = _owned_job(candidate, root) or _owned_job(candidate, candidate.parent.parent)
    if job is None:
        return False
    with _lock:
        _active_jobs.discard(job)
        automatic = _automatic_cleanup
    return remove_job(job, job.parent.parent) if automatic else True


def _directory_size(path: Path) -> int:
    total = 0
    for item in path.rglob("*"):
        try:
            if item.is_file() and not item.is_symlink():
                total += item.stat().st_size
        except OSError:
            continue
    return total


def clean_cache(older_than_seconds: float | None = None) -> tuple[int, int]:
    """Remove owned cache jobs/reports and return (items, bytes)."""
    root = ensure_cache_root()
    cutoff = None if older_than_seconds is None else time.time() - older_than_seconds
    removed = 0
    bytes_removed = 0
    for kind in ("imports", "exports"):
        for candidate in tuple((root / kind).iterdir()):
            job = _owned_job(candidate)
            if job is None or not job.is_dir():
                continue
            with _lock:
                if job in _active_jobs:
                    continue
            try:
                if cutoff is not None and job.stat().st_mtime > cutoff:
                    continue
                bytes_removed += _directory_size(job)
                shutil.rmtree(job)
                removed += 1
            except OSError:
                continue

    # Backup histories are deliberately longer-lived than transient jobs: as long as the
    # plugin's Settings keep backups, since the plugin's model backups live here too.
    backup_cutoff = time.time() - backup_retention_days() * 24 * 60 * 60
    for target in tuple((root / "backups").iterdir()):
        if target.is_symlink() or not target.is_dir() or not re_full_hash(target.name):
            continue
        for candidate in tuple(target.iterdir()):
            try:
                match = BACKUP_FILE_RE.match(candidate.name)
                created = datetime.strptime(
                    match.group("stamp"), "%Y%m%dT%H%M%S.%fZ"
                ).replace(tzinfo=timezone.utc).timestamp() if match else None
                if (candidate.is_symlink() or not candidate.is_file() or
                        created is None or created > backup_cutoff):
                    continue
                bytes_removed += candidate.stat().st_size
                candidate.unlink()
                removed += 1
                # The plugin keeps a hair model backup's EST entries beside it.
                est_state = candidate.with_name(candidate.name + ".est.json")
                if est_state.is_file() and not est_state.is_symlink():
                    bytes_removed += est_state.stat().st_size
                    est_state.unlink()
            except (OSError, ValueError):
                continue

    diagnostics = diagnostics_root()
    if diagnostics.is_dir():
        reports = []
        for candidate in tuple(diagnostics.iterdir()):
            try:
                if candidate.is_symlink() or not candidate.is_file() or candidate.suffix.casefold() != ".json":
                    continue
                if (len(candidate.stem) != DIAGNOSTIC_ID_LENGTH or
                        any(character not in "0123456789abcdef" for character in candidate.stem.casefold())):
                    continue
                stat = candidate.stat()
                if cutoff is None or stat.st_mtime <= cutoff:
                    bytes_removed += stat.st_size
                    candidate.unlink()
                    removed += 1
                else:
                    reports.append((stat.st_mtime, stat.st_size, candidate))
            except (OSError, ValueError):
                continue

        reports.sort(reverse=True)
        retained_count = 0
        retained_bytes = 0
        for _modified, size, candidate in reports:
            if retained_count < MAX_DIAGNOSTIC_REPORTS and retained_bytes + size <= MAX_DIAGNOSTIC_BYTES:
                retained_count += 1
                retained_bytes += size
                continue
            try:
                candidate.unlink()
                removed += 1
                bytes_removed += size
            except OSError:
                continue
    return removed, bytes_removed


def re_full_hash(value: str) -> bool:
    return len(value) == 64 and all(char in "0123456789abcdef" for char in value)


def backup_directory(target_file: str | Path, create: bool = False) -> Path:
    """Return the managed Simple Export history keyed by canonical output path."""
    target = Path(target_file).expanduser().resolve()
    target_id = hashlib.sha256(str(target).casefold().encode("utf-8")).hexdigest()
    directory = ensure_cache_root() / "backups" / target_id
    if create:
        directory.mkdir(exist_ok=True)
        marker = directory / ".target.json"
        if not marker.exists():
            marker.write_text(json.dumps({"targetPath": str(target)}), encoding="utf-8")
    return directory


def stage_import(data: dict) -> dict:
    """Copy a validated handoff into the add-on-owned cache before queueing."""
    source_value = Path(data.get("filePath", ""))
    try:
        source_model = source_value.resolve()
        source_is_valid = (
            not source_value.is_symlink()
            and source_model.suffix.casefold() == ".mdl"
            and source_model.is_file()
        )
        model_size = source_model.stat().st_size if source_is_valid else 0
    except OSError as error:
        raise CacheStagingError(
            "file_staging", "model_file_unavailable",
            "Blender could not access the temporary model file.",
            "Check that Blender and FFXIV run as the same Windows user, then try importing again.") from error
    if not source_is_valid:
        raise CacheStagingError(
            "file_staging", "model_file_unavailable",
            "Blender could not access the temporary model file.",
            "Check that Blender and FFXIV run as the same Windows user, then try importing again.")
    if model_size <= 0 or model_size > MAX_MODEL_BYTES:
        raise CacheStagingError(
            "file_staging", "model_size_unsupported",
            "The temporary model file is empty or exceeds the 512 MiB import limit.",
            "Check that the source model is valid and reduce its size, then try again.")

    try:
        job = create_job("imports")
    except (OSError, ValueError) as error:
        raise CacheStagingError(
            "file_staging", "cache_unavailable",
            "Blender could not prepare the import in the cache folder.",
            "Set a writable cache folder in XIV Instant Edit's settings, then try again.") from error
    try:
        target_model = job / source_model.name
        try:
            shutil.copyfile(source_model, target_model)
        except OSError as error:
            raise CacheStagingError(
                "file_staging", "model_copy_failed",
                "Blender could not copy the temporary model into the cache folder.",
                "Check that Blender can access the cache folder, then try again.") from error
        result = dict(data)
        result["filePath"] = str(target_model)
        result["cacheJobDirectory"] = str(job)

        manifest_value = data.get("previewManifestPath", "")
        if manifest_value:
            raw_manifest = Path(manifest_value)
            try:
                manifest = raw_manifest.resolve()
                preview_root = manifest.parent.resolve()
            except OSError as error:
                raise CacheStagingError(
                    "preview_staging", "preview_manifest_unavailable",
                    "Blender could not access the material preview data.",
                    "Turn off material previews or check that Blender can access the preview files.") from error
            if (
                manifest.name != "materials.json"
                or preview_root.name != "preview"
                or preview_root.parent.resolve() != source_model.parent.resolve()
                or raw_manifest.is_symlink()
                or not manifest.is_file()
            ):
                raise CacheStagingError(
                    "preview_staging", "preview_manifest_invalid",
                    "The material preview data is missing or outside the preview bundle.",
                    "Turn off material previews and try again, or import again with matching plugin and add-on versions.")

            target_preview = job / "preview"
            target_preview.mkdir()
            total_bytes = 0
            file_count = 0
            for source in preview_root.rglob("*"):
                if source.is_dir():
                    continue
                file_count += 1
                if file_count > MAX_PREVIEW_FILES or source.is_symlink():
                    raise CacheStagingError(
                        "preview_staging", "preview_bundle_unsafe",
                        "The material preview bundle contains too many files or a symbolic link.",
                        "Turn off material previews or remove symbolic links from the preview folder.")
                resolved = source.resolve()
                try:
                    relative = resolved.relative_to(preview_root)
                except ValueError as error:
                    raise CacheStagingError(
                        "preview_staging", "preview_bundle_unsafe",
                        "The material preview bundle contains a file outside its source folder.",
                        "Turn off material previews and try importing again.") from error
                if resolved.suffix.casefold() not in {".json", ".rgba"}:
                    raise CacheStagingError(
                        "preview_staging", "preview_file_unsupported",
                        "The material preview bundle contains an unsupported file type.",
                        "Recreate the preview bundle with JSON and RGBA files only.")
                try:
                    size = resolved.stat().st_size
                except OSError as error:
                    raise CacheStagingError(
                        "preview_staging", "preview_file_unavailable",
                        "Blender could not read a file in the material preview bundle.",
                        "Turn off material previews or check that Blender can access the preview files.") from error
                total_bytes += size
                if total_bytes > MAX_PREVIEW_BYTES:
                    raise CacheStagingError(
                        "preview_staging", "preview_bundle_too_large",
                        "The material preview bundle exceeds the 1 GiB limit.",
                        "Turn off material previews or reduce the number and size of preview textures.")
                destination = target_preview / relative
                destination.parent.mkdir(parents=True, exist_ok=True)
                try:
                    shutil.copyfile(resolved, destination)
                except OSError as error:
                    raise CacheStagingError(
                        "preview_staging", "preview_copy_failed",
                        "Blender could not copy the material preview bundle into the cache folder.",
                        "Set a writable cache folder in XIV Instant Edit's settings or turn off material previews, then try again.") from error
            target_manifest = target_preview / "materials.json"
            if not target_manifest.is_file():
                raise CacheStagingError(
                    "preview_staging", "preview_manifest_missing",
                    "The material preview bundle does not contain materials.json.",
                    "Recreate the preview bundle or turn off material previews, then try again.")
            result["previewManifestPath"] = str(target_manifest)
        return result
    except Exception:
        remove_job(job)
        raise
