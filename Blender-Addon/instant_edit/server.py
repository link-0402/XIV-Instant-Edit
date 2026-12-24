# Modified for XIV Instant Edit, 2026.
import json
import os
import re
import socket
import threading
import time
import tomllib
import uuid
from contextlib import contextmanager
from pathlib import Path

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from queue       import Empty, Full, Queue
from types       import SimpleNamespace

import bpy

from .context import (CONTEXT_FIELDS, SCHEMA as CONTEXT_SCHEMA, SUPPORTED_VERSIONS as SUPPORTED_CONTEXT_VERSIONS,
                      context_default, is_safe_game_model_path)
from .cache import CacheStagingError, STALE_SECONDS, cache_root, finish_job, valid_backup_retention_days
from . import character as character_send
from .character import parse_request as parse_character, to_property as character_property
from .diagnostics import BridgeRequestError, record_failure, sanitize_text
from .plugin_http import post_json
from .racial_scaling import parse_request as parse_racial_scaling
from .validation import ValidationError, validate_string


MAX_IMPORT_BODY_SIZE = 1024 * 1024
MAX_IMPORT_QUEUE_SIZE = 32
# How often the queue is checked, and how soon the next queued import runs after one.
IMPORT_POLL_SECONDS = 0.5
NEXT_IMPORT_SECONDS = 0.01
REQUEST_TIMEOUT_SECONDS = 5
IMPORT_OPTIONS_CAPABILITY = "instant-edit.import-options.v1"
MATERIAL_PREVIEW_CAPABILITY = "instant-edit.material-preview.v1"
CACHE_HANDOFF_CAPABILITY = "instant-edit.cache-handoff.v1"
TEXTURE_CACHE_CAPABILITY = "instant-edit.texture-cache.v1"
CACHE_SETTINGS_CAPABILITY = "instant-edit.cache-settings.v1"
VANILLA_CONTEXT_CAPABILITY = "instant-edit.vanilla-context.v1"
STRUCTURED_ERRORS_CAPABILITY = "instant-edit.structured-errors.v1"
IMPORT_STATUS_CAPABILITY = "instant-edit.import-status.v1"
# What an import request carries as importReport when the plugin also wants to hear of an import that
# went through; older plugins refuse such a status.
IMPORT_REPORT_CAPABILITY = "instant-edit.import-report.v1"
# The plugin refuses a longer report (see its ImportReport).
MAX_REPORTED_PARTS = 32
MAX_REPORTED_PART_LENGTH = 64
ANIMATION_IMPORT_CAPABILITY = "instant-edit.animation-import.v1"
# Imports may carry the model's game skeleton (see skeleton.py).
IMPORT_SKELETON_CAPABILITY = "instant-edit.import-skeleton.v1"
# Imports may belong to a whole-character send that shares one armature (see character.py), and
# animations may name that send's armature; /status reports how many imports are still pending.
CHARACTER_IMPORT_CAPABILITY = "instant-edit.character-import.v1"
# The plugin may read an armature's motion back (see animation_read.py).
ANIMATION_READ_CAPABILITY = "instant-edit.animation-read.v1"
# The plugin may list the armature's actions for its picker and read a named one.
ANIMATION_ACTIONS_CAPABILITY = "instant-edit.animation-actions.v1"
# The plugin may send loose model files (.mdl, .fbx, .gltf, .glb, .dae) for Simple Import, such as the
# models of an extracted package.
IMPORT_FILES_CAPABILITY = "instant-edit.import-files.v1"
MAX_IMPORT_FILES = 64
IMPORT_FILE_SUFFIXES = (".mdl", ".fbx", ".gltf", ".glb", ".dae")
# How long a file import waits for Blender's main thread before the plugin hears it is queued.
IMPORT_FILES_WAIT_SECONDS = 60
MAX_ANIMATION_QUEUE_SIZE = 4
# How long an animation request waits for Blender's main thread to key it, so the plugin
# can report the result. Blender busy with a modal tool keeps the request queued instead.
ANIMATION_APPLY_WAIT_SECONDS = 20
# How long a read waits for Blender's main thread. The plugin gives up after two minutes; a read
# that has not run by then is dropped instead of answering nobody.
ANIMATION_READ_WAIT_SECONDS = 110

# While the port is taken, for instance by another Blender, Blender tries it again this often.
LISTENER_RETRY_SECONDS = 3.0
LISTENER_UNAVAILABLE = "XIV Instant Edit listener unavailable"

LOOPBACK_HOSTS = frozenset({"127.0.0.1", "localhost"})

IMPORT_UNDO_MESSAGE = "XIV Instant Edit import"

_import_queue: Queue = Queue(maxsize=MAX_IMPORT_QUEUE_SIZE)
_animation_queue: Queue = Queue(maxsize=MAX_ANIMATION_QUEUE_SIZE)
_server              = None
_thread               = None
_port                 = 42424
_server_error         = ""
# Whether the add-on wants a listener: start_server sets it and stop_server clears it.
_listener_wanted      = False


def _load_addon_version(manifest_path: Path | None = None) -> str | None:
    """Read the installed extension version from its manifest."""
    manifest_path = manifest_path or Path(__file__).resolve().parents[1] / "blender_manifest.toml"
    try:
        with manifest_path.open("rb") as manifest_file:
            version = tomllib.load(manifest_file).get("version")
    except (OSError, tomllib.TOMLDecodeError):
        return None
    return version.strip() if isinstance(version, str) and version.strip() else None


ADDON_VERSION = _load_addon_version()


def _status_payload() -> dict:
    return {
        "ok": True,
        "ready": True,
        "addon": "XIV Instant Edit",
        "addonId": "xiv_instant_edit",
        "addonVersion": ADDON_VERSION,
        "cacheRoot": str(cache_root()),
        "capabilities": [
            IMPORT_OPTIONS_CAPABILITY,
            MATERIAL_PREVIEW_CAPABILITY,
            CACHE_HANDOFF_CAPABILITY,
            TEXTURE_CACHE_CAPABILITY,
            CACHE_SETTINGS_CAPABILITY,
            VANILLA_CONTEXT_CAPABILITY,
            STRUCTURED_ERRORS_CAPABILITY,
            IMPORT_STATUS_CAPABILITY,
            ANIMATION_IMPORT_CAPABILITY,
            IMPORT_SKELETON_CAPABILITY,
            CHARACTER_IMPORT_CAPABILITY,
            ANIMATION_READ_CAPABILITY,
            ANIMATION_ACTIONS_CAPABILITY,
            IMPORT_FILES_CAPABILITY,
        ],
        # Imports queued or running: a character send waits for its models before its pose.
        "pendingImports": _import_queue.unfinished_tasks,
        # Whether the imports wait for the user to say if a character's previous send may go.
        "waitingForAnswer": _held_import is not None,
    }


def _string(data: dict, *names: str, required: bool = False, max_length: int = 1024) -> str:
    value = next((data.get(name) for name in names if name in data), "")
    label = names[0]
    message = f"{label} must be non-empty text" if required else f"{label} must be text"
    try:
        return validate_string(value, message, max_length=max_length, allow_none=not required, require_non_empty=required)
    except ValidationError as error:
        raise BridgeRequestError(
            "request_validation",
            f"invalid_{_snake_case(label)}",
            str(error),
            "Update the XIV Instant Edit plugin and Blender add-on, then retry the import.",
        ) from error


def _snake_case(value: str) -> str:
    return re.sub(r"(?<!^)(?=[A-Z])", "_", value).lower()


def _normalise_import_options(value) -> dict:
    """Validate and normalize optional scene setup requested by the plugin."""
    if value is None:
        return {
            "armatureMode": "generated",
            "targetObject": "Skeleton",
            "applyTexturesAndMaterials": False,
            "excludeBodyAndGeneralMaterials": False,
        }
    if not isinstance(value, dict):
        raise BridgeRequestError(
            "request_validation", "invalid_import_options",
            "The import options data is invalid.",
            "Reset the import options or update the XIV Instant Edit plugin and Blender add-on.")

    mode = value.get("armatureMode", "generated")
    target = value.get("targetObject", "Skeleton")
    if not isinstance(mode, str) or mode not in {"generated", "existing"}:
        raise BridgeRequestError(
            "request_validation", "invalid_armature_mode",
            "The armature mode is invalid.",
            "Choose Generated or Existing Skeleton and retry.")
    if not isinstance(target, str) or not target.strip() or len(target) > 128:
        raise BridgeRequestError(
            "request_validation", "invalid_armature_target",
            "The target armature name is empty or longer than 128 characters.",
            "Choose an existing Blender armature with a shorter name.")
    apply_preview = value.get("applyTexturesAndMaterials", False)
    if not isinstance(apply_preview, bool):
        raise BridgeRequestError(
            "request_validation", "invalid_material_preview_option",
            "The material preview option is invalid.",
            "Reset the import options or update the XIV Instant Edit plugin and Blender add-on.")
    exclude_body = value.get("excludeBodyAndGeneralMaterials", False)
    if not isinstance(exclude_body, bool):
        raise BridgeRequestError(
            "request_validation", "invalid_material_exclusion_option",
            "The body-material exclusion option is invalid.",
            "Reset the import options or update the XIV Instant Edit plugin and Blender add-on.")
    if exclude_body and not apply_preview:
        raise BridgeRequestError(
            "request_validation", "material_exclusion_requires_preview",
            "Body and general materials can only be excluded when material previews are enabled.",
            "Enable material previews or disable the exclusion option.")
    return {
        "armatureMode": mode,
        "targetObject": target.strip(),
        "applyTexturesAndMaterials": apply_preview,
        "excludeBodyAndGeneralMaterials": exclude_body,
    }


def _failure(
    status: int | None,
    operation: str,
    stage: str,
    code: str,
    cause: str,
    remedy: str,
    *,
    endpoint: str,
    exception: BaseException | None = None,
    metadata: dict | None = None,
) -> dict:
    payload = record_failure(
        component="blender_addon",
        operation=operation,
        stage=stage,
        code=code,
        cause=cause,
        remedy=remedy,
        endpoint=endpoint,
        http_status=status,
        exception=exception,
        metadata={"addonVersion": ADDON_VERSION or "unknown", **(metadata or {})},
    )
    print(
        "XIV Instant Edit bridge failure "
        f"{payload['diagnosticId'][:8]}: {operation}/{stage}/{code}: {payload['cause']}"
    )
    return payload


def _send_import_failure_callback(data: dict, failure: dict) -> None:
    _post_import_status(data, {
        "status": "failed",
        "component": failure.get("component", "blender_addon"),
        "operation": failure.get("operation", "import"),
        "stage": failure.get("stage", "import_processing"),
        "code": failure.get("code", "import_processing_failed"),
        "cause": failure.get("cause", "The queued Blender import failed."),
        "remedy": failure.get("remedy", "Review the Blender diagnostic report and retry."),
        "diagnosticId": failure.get("diagnosticId", ""),
    })


def _post_import_status(data: dict, outcome: dict) -> None:
    """Tell the plugin that sent an import how it went."""
    port = data.get("callbackPort", 0)
    if not isinstance(port, int) or not 1 <= port <= 65535:
        return
    payload = {
        "schema": "instant-edit.import-status",
        "version": 1,
        "pluginInstanceId": data.get("pluginInstanceId", ""),
        "contextId": data.get("contextId", ""),
        "importId": data.get("importId", ""),
        "capability": data.get("capability", ""),
        **outcome,
    }
    try:
        status, body = post_json(
            port, "/import/status", payload,
            timeout=2, max_response_size=64 * 1024)
        if not 200 <= status < 300:
            print(
                f"XIV Instant Edit: import status \"{outcome['status']}\" was rejected "
                f"with HTTP {status}: {sanitize_text(body.decode('utf-8', errors='replace'))}"
            )
    except Exception as error:
        print(f"XIV Instant Edit: could not deliver import status \"{outcome['status']}\": {sanitize_text(error)}")


def _notify_import_failure(data: dict, failure: dict) -> None:
    threading.Thread(
        target=_send_import_failure_callback,
        args=(dict(data), dict(failure)),
        name="XIV Instant Edit import failure callback",
        daemon=True,
    ).start()


def _notify_import_finished(data: dict, skipped_parts: list[str]) -> None:
    """Tell a plugin that asked for it that an import went through, without the parts Blender couldn't read."""
    if data.get("importReport") != IMPORT_REPORT_CAPABILITY:
        return
    outcome = {
        "status": "imported_with_warnings" if skipped_parts else "imported",
        "component": "blender_addon",
        "operation": "import",
        "skippedParts": [sanitize_text(name, MAX_REPORTED_PART_LENGTH) for name in skipped_parts[:MAX_REPORTED_PARTS]],
        "skippedPartCount": len(skipped_parts),
    }
    threading.Thread(
        target=_post_import_status,
        args=(dict(data), outcome),
        name="XIV Instant Edit import report",
        daemon=True,
    ).start()


def _stage_import_skeleton(data: dict) -> dict:
    """Write a staged import's skeleton into its cache job, where the queued import reads it."""
    if data.get("skeleton") is None:
        # Nothing to stage; skip importing the skeleton module, which needs numpy.
        return {key: value for key, value in data.items() if key != "skeleton"}
    from .cache import remove_job
    from .skeleton import stage_skeleton

    try:
        return stage_skeleton(data)
    except OSError as error:
        remove_job(data.get("cacheJobDirectory", ""))
        raise CacheStagingError(
            "file_staging", "skeleton_staging_failed",
            "Blender could not save the model's skeleton to the cache.",
            "Check that the cache folder is writable, then retry the import.") from error


def _host_allowed(host_header: str | None, port: int) -> bool:
    """True when a Host header addresses this listener by a loopback name and port."""
    host, separator, host_port = (host_header or "").strip().lower().rpartition(":")
    return separator == ":" and host in LOOPBACK_HOSTS and host_port == str(port)


def _release_import_job(data: dict) -> None:
    """Finish the staged cache job of a queued import once Blender is done with it.

    The import operator normally does this itself. This covers imports that
    fail before the operator's own cleanup runs (its poll, argument conversion
    or an unexpected exception); an active job is never cleaned automatically,
    so it would otherwise stay on disk until Blender restarts. Finishing a job
    that is already finished is harmless.
    """
    cache_job = data.get("cacheJobDirectory", "")
    if not cache_job:
        return
    try:
        finish_job(cache_job)
    except OSError as error:
        print(f"XIV Instant Edit: could not remove import cache job: {sanitize_text(error)}")


def _request_metadata(data: dict | None) -> dict:
    if not isinstance(data, dict):
        return {"pluginVersion": "unknown"}
    options = data.get("importOptions")
    return {
        "pluginVersion": data.get("pluginVersion", "unknown"),
        "protocolSchema": data.get("schema", "unknown"),
        "protocolVersion": data.get("version", "unknown"),
        "importId": data.get("importId", "unknown"),
        "sourceKind": data.get("sourceKind", "unknown"),
        "objectIndex": data.get("objectIndex", "unknown"),
        "materialPreviewRequested": (
            options.get("applyTexturesAndMaterials", False)
            if isinstance(options, dict) else False
        ),
    }


class _ImportHandler(BaseHTTPRequestHandler):

    def setup(self) -> None:
        super().setup()
        self.connection.settimeout(REQUEST_TIMEOUT_SECONDS)

    def _request_allowed(self, *, body_type: str | None = None) -> bool:
        """Refuse requests that a web page in the user's browser could have caused.

        The listener has no credentials and any page can address 127.0.0.1, so
        only requests that look like they came from the plugin are served:

        * Browsers add an Origin header to cross-origin requests and to every
          POST, and Sec-Fetch-Site to every request; the plugin's HttpClient
          sends neither.
        * A DNS-rebinding page reaches this port under its own hostname, so its
          Host header is not a loopback address.
        * Without a CORS preflight, which this server never answers, a page can
          only send a "simple" POST (text/plain or form content types), so a
          body must be declared as the endpoint's type (``body_type``).

        A rejection is answered without writing a diagnostic report, so a page
        cannot fill the report folder.
        """
        if self.headers.get("Origin") is not None or self.headers.get("Sec-Fetch-Site") is not None:
            self._respond_rejected(
                403, "origin_not_allowed",
                "The Blender listener does not accept requests from web pages.")
            return False
        if not _host_allowed(self.headers.get("Host"), self.server.server_address[1]):
            self._respond_rejected(
                403, "host_not_allowed",
                "The Blender listener only accepts requests sent to its local address.")
            return False
        if body_type is not None and self.headers.get_content_type() != body_type:
            self._respond_rejected(
                415, "unsupported_media_type",
                f"This Blender listener endpoint only accepts {body_type} data.")
            return False
        return True

    def _respond_rejected(self, status: int, code: str, cause: str) -> None:
        self._respond(status, {
            "ok": False,
            "error": cause,
            "component": "blender_addon",
            "operation": "http_request",
            "stage": "request_authorization",
            "code": code,
            "cause": cause,
            "remedy": "Send requests from the XIV Instant Edit plugin directly to Blender's local address.",
        })

    def do_GET(self) -> None:
        if not self._request_allowed():
            return
        if self.path.rstrip("/") == "/status":
            self._respond(200, _status_payload())
        else:
            self._respond(404, _failure(
                404, "http_request", "routing", "endpoint_not_found",
                "The Blender add-on does not recognise this request.",
                "Update the XIV Instant Edit plugin and Blender add-on, and check the Blender port.",
                endpoint=self.path,
            ))

    def do_POST(self) -> None:
        endpoint = self.path.rstrip("/")
        # Animation takes are binary and every other endpoint takes JSON. A page can
        # send neither type without a CORS preflight, which this listener never answers.
        body_type = "application/octet-stream" if endpoint == "/animation" else "application/json"
        if not self._request_allowed(body_type=body_type):
            return
        if endpoint == "/animation":
            self._handle_animation()
            return
        if endpoint == "/animation/read":
            self._handle_animation_read()
            return
        if endpoint == "/animation/actions":
            self._handle_animation_read(actions=True)
            return
        if endpoint == "/import/files":
            self._handle_import_files()
            return
        is_cache_settings = endpoint == "/settings/cache"
        if endpoint != "/import" and not is_cache_settings:
            self._respond(404, _failure(
                404, "http_request", "routing", "endpoint_not_found",
                "The Blender add-on does not recognise this request.",
                "Update the XIV Instant Edit plugin and Blender add-on, and check the Blender port.",
                endpoint=self.path,
            ))
            return

        data = None
        try:
            length_header = self.headers.get("Content-Length")
            if length_header is None:
                self._respond(411, _failure(
                    411, "import", "request_receipt", "content_length_missing",
                    "The import request is missing its content length.",
                    "Update both XIV Instant Edit components and retry.",
                    endpoint=self.path,
                ))
                return

            try:
                length = int(length_header)
            except ValueError as error:
                self._respond(400, _failure(
                    400, "import", "request_receipt", "content_length_invalid",
                    "The import request has an invalid content length.",
                    "Update both XIV Instant Edit components and retry.",
                    endpoint=self.path, exception=error,
                ))
                return
            if length < 0:
                self._respond(400, _failure(
                    400, "import", "request_receipt", "content_length_invalid",
                    "The import request has a negative content length.",
                    "Update both XIV Instant Edit components and retry.",
                    endpoint=self.path,
                ))
                return
            if length > MAX_IMPORT_BODY_SIZE:
                self._respond(413, _failure(
                    413, "import", "request_receipt", "request_body_too_large",
                    "The import request exceeds the 1 MiB limit.",
                    "Disable material previews or update the XIV Instant Edit plugin and Blender add-on.",
                    endpoint=self.path,
                ))
                return

            body = self.rfile.read(length)
            if len(body) != length:
                self._respond(400, _failure(
                    400, "import", "request_receipt", "request_body_incomplete",
                    "The connection ended before Blender received the complete import request.",
                    "Retry the import and check local security software if it happens repeatedly.",
                    endpoint=self.path,
                ))
                return

            try:
                data = json.loads(body)
            except UnicodeDecodeError as error:
                self._respond(400, _failure(
                    400, "import", "request_parsing", "invalid_utf8",
                    "The import request text could not be decoded.",
                    "Update both XIV Instant Edit components and retry.",
                    endpoint=self.path, exception=error,
                ))
                return
            except json.JSONDecodeError as error:
                self._respond(400, _failure(
                    400, "import", "request_parsing", "invalid_json",
                    "The import request data could not be read.",
                    "Update both XIV Instant Edit components and retry.",
                    endpoint=self.path, exception=error,
                ))
                return
            if is_cache_settings:
                data = self._validate_cache_settings(data)
                from .cache import STALE_SECONDS, clean_cache, configure_cache
                try:
                    root = configure_cache(data["cacheDirectory"], data["automaticCleanup"], data["backupRetentionDays"])
                except Exception as error:
                    raise BridgeRequestError(
                        "cache_configuration", "cache_configuration_failed",
                        "Blender could not use the cache folder from the in-game plugin.",
                        "Set a writable local cache folder in XIV Instant Edit's in-game settings, then retry.") from error
                if data["automaticCleanup"]:
                    try:
                        clean_cache(STALE_SECONDS)
                    except Exception as error:
                        print(f"XIV Instant Edit: cache cleanup after synchronization failed: {sanitize_text(error)}")
                self._respond(200, {
                    "ok": True,
                    "cacheDirectory": str(data["cacheDirectory"]),
                    "cacheRoot": str(root),
                })
                return

            data = self._validate_import(data)
            from .cache import stage_import

            data = _stage_import_skeleton(stage_import(data))
        except (socket.timeout, TimeoutError):
            self._respond(408, _failure(
                408, "import", "request_receipt", "request_body_timeout",
                "Blender timed out while receiving the import request.",
                "Retry the import and check for heavy system load or local filtering software.",
                endpoint=self.path,
            ))
            return
        except (BridgeRequestError, CacheStagingError) as error:
            operation = "cache_settings" if is_cache_settings else "import"
            self._respond(400, _failure(
                400, operation, error.stage, error.code, error.cause, error.remedy,
                endpoint=self.path, exception=error,
                metadata=_request_metadata(data),
            ))
            return
        except Exception as e:
            operation = "cache_settings" if is_cache_settings else "import"
            self._respond(400, _failure(
                400, operation, "cache_configuration" if is_cache_settings else "file_staging",
                "cache_configuration_failed" if is_cache_settings else "handoff_staging_failed",
                "Blender could not use the cache folder from the in-game plugin." if is_cache_settings else "Blender could not check or copy the import files.",
                "Set a writable local cache folder in XIV Instant Edit's in-game settings, then retry." if is_cache_settings else "Check that the cache folder is writable and retry the import.",
                endpoint=self.path, exception=e,
                metadata=_request_metadata(data),
            ))
            return

        try:
            _import_queue.put_nowait(data)
        except Full:
            cache_job = data.get("cacheJobDirectory", "")
            if cache_job:
                from .cache import remove_job
                remove_job(cache_job)
            self._respond(503, _failure(
                503, "import", "queueing", "import_queue_full",
                "Blender's XIV Instant Edit import queue is full.",
                "Wait for current imports to finish, then retry.",
                endpoint=self.path,
                metadata=_request_metadata(data),
            ))
            return
        self._respond(200, {"ok": True, "queued": True, "cached": True})

    def _handle_animation(self) -> None:
        """Receive a take, have Blender's main thread key it, and report the result."""
        from .animation import MAX_BODY_SIZE, parse_take

        try:
            length_header = self.headers.get("Content-Length")
            try:
                length = int(length_header) if length_header is not None else -1
            except ValueError:
                length = -1
            if length < 0:
                status = 411 if length_header is None else 400
                self._respond(status, _failure(
                    status, "animation_import", "request_receipt", "content_length_invalid",
                    "The animation request has an invalid content length.",
                    "Update both XIV Instant Edit components and retry.",
                    endpoint=self.path,
                ))
                return
            if length > MAX_BODY_SIZE:
                self._respond(413, _failure(
                    413, "animation_import", "request_receipt", "request_body_too_large",
                    f"The animation exceeds Blender's {MAX_BODY_SIZE // (1024 * 1024)} MiB limit.",
                    "Record a shorter take, then send it again.",
                    endpoint=self.path,
                ))
                return
            body = self.rfile.read(length)
            if len(body) != length:
                self._respond(400, _failure(
                    400, "animation_import", "request_receipt", "request_body_incomplete",
                    "The connection ended before Blender received the complete animation.",
                    "Send the animation again and check local security software if it happens repeatedly.",
                    endpoint=self.path,
                ))
                return
            take = parse_take(body)
        except (socket.timeout, TimeoutError):
            self._respond(408, _failure(
                408, "animation_import", "request_receipt", "request_body_timeout",
                "Blender timed out while receiving the animation.",
                "Send the animation again and check for heavy system load or local filtering software.",
                endpoint=self.path,
            ))
            return
        except BridgeRequestError as error:
            self._respond(400, _failure(
                400, "animation_import", error.stage, error.code, error.cause, error.remedy,
                endpoint=self.path, exception=error,
            ))
            return

        job = {"take": take, "done": threading.Event(), "result": None, "failure": None}
        try:
            _animation_queue.put_nowait(job)
        except Full:
            self._respond(503, _failure(
                503, "animation_import", "queueing", "animation_queue_full",
                "Blender is still keying earlier animations.",
                "Wait until they appear in Blender, then send the animation again.",
                endpoint=self.path,
            ))
            return
        if not job["done"].wait(ANIMATION_APPLY_WAIT_SECONDS):
            self._respond(202, {"ok": True, "queued": True, "applied": False})
            return
        if job["failure"] is not None:
            self._respond(422, job["failure"])
            return
        self._respond(200, {"ok": True, "queued": False, "applied": True, **job["result"]})

    def _handle_animation_read(self, actions: bool = False) -> None:
        """Have Blender's main thread read the armature's motion for the plugin, and return it; with
        ``actions``, list the animations the plugin's picker offers instead."""
        from .animation_read import MAX_REQUEST_SIZE, parse_actions_request, parse_read_request

        operation = "animation_actions" if actions else "animation_read"
        try:
            length_header = self.headers.get("Content-Length")
            try:
                length = int(length_header) if length_header is not None else -1
            except ValueError:
                length = -1
            if length < 0:
                status = 411 if length_header is None else 400
                self._respond(status, _failure(
                    status, operation, "request_receipt", "content_length_invalid",
                    "The read request has an invalid content length.",
                    "Update both XIV Instant Edit components and retry.",
                    endpoint=self.path,
                ))
                return
            if length > MAX_REQUEST_SIZE:
                self._respond(413, _failure(
                    413, operation, "request_receipt", "request_body_too_large",
                    f"The read request exceeds Blender's {MAX_REQUEST_SIZE // (1024 * 1024)} MiB limit.",
                    "Update both XIV Instant Edit components and retry.",
                    endpoint=self.path,
                ))
                return
            body = self.rfile.read(length)
            if len(body) != length:
                self._respond(400, _failure(
                    400, operation, "request_receipt", "request_body_incomplete",
                    "The connection ended before Blender received the complete read request.",
                    "Read the animation again and check local security software if it happens repeatedly.",
                    endpoint=self.path,
                ))
                return
            request = (parse_actions_request if actions else parse_read_request)(body)
        except (socket.timeout, TimeoutError):
            self._respond(408, _failure(
                408, operation, "request_receipt", "request_body_timeout",
                "Blender timed out while receiving the read request.",
                "Read the animation again and check for heavy system load or local filtering software.",
                endpoint=self.path,
            ))
            return
        except BridgeRequestError as error:
            self._respond(400, _failure(
                400, operation, error.stage, error.code, error.cause, error.remedy,
                endpoint=self.path, exception=error,
            ))
            return

        job = {"actions" if actions else "read": request, "done": threading.Event(), "result": None, "body": None, "failure": None,
               "abandoned": False}
        try:
            _animation_queue.put_nowait(job)
        except Full:
            self._respond(503, _failure(
                503, operation, "queueing", "animation_queue_full",
                "Blender is still keying or reading earlier animations.",
                "Wait until they finish, then read the animation again.",
                endpoint=self.path,
            ))
            return
        if not job["done"].wait(ANIMATION_APPLY_WAIT_SECONDS if actions else ANIMATION_READ_WAIT_SECONDS):
            job["abandoned"] = True
            self._respond(503, _failure(
                503, operation, "animation_processing", "animation_read_timeout",
                "Blender took too long to read the animation.",
                "Shorten the scene range or close heavy scenes, then try again.",
                endpoint=self.path,
            ))
            return
        if job["failure"] is not None:
            self._respond(422, job["failure"])
        elif actions:
            self._respond(200, {"ok": True, **job["result"]})
        else:
            self._respond_bytes(200, job["body"])

    def _handle_import_files(self) -> None:
        """Have Blender's main thread import loose model files with Simple Import, and report the result."""
        try:
            length_header = self.headers.get("Content-Length")
            try:
                length = int(length_header) if length_header is not None else -1
            except ValueError:
                length = -1
            if length < 0 or length > MAX_IMPORT_BODY_SIZE:
                status = 411 if length_header is None else 413 if length > 0 else 400
                self._respond(status, _failure(
                    status, "import_files", "request_receipt", "content_length_invalid",
                    "The file import request has an invalid content length.",
                    "Update both XIV Instant Edit components and retry.",
                    endpoint=self.path,
                ))
                return
            body = self.rfile.read(length)
            if len(body) != length:
                self._respond(400, _failure(
                    400, "import_files", "request_receipt", "request_body_incomplete",
                    "The connection ended before Blender received the complete file import request.",
                    "Send the files again.",
                    endpoint=self.path,
                ))
                return
            files, stash_folders = parse_import_files(body)
        except (socket.timeout, TimeoutError):
            self._respond(408, _failure(
                408, "import_files", "request_receipt", "request_body_timeout",
                "Blender timed out while receiving the file import request.",
                "Send the files again.",
                endpoint=self.path,
            ))
            return
        except BridgeRequestError as error:
            self._respond(400, _failure(
                400, "import_files", error.stage, error.code, error.cause, error.remedy,
                endpoint=self.path, exception=error,
            ))
            return

        # Runs with the animations, once no Instant Edit import is pending.
        job = {"files": files, "stash_folders": stash_folders, "done": threading.Event(), "result": None, "failure": None}
        try:
            _animation_queue.put_nowait(job)
        except Full:
            self._respond(503, _failure(
                503, "import_files", "queueing", "import_queue_full",
                "Blender is still busy with earlier requests.",
                "Wait a moment, then send the files again.",
                endpoint=self.path,
            ))
            return
        if not job["done"].wait(IMPORT_FILES_WAIT_SECONDS):
            self._respond(202, {"ok": True, "queued": True, "imported": False})
            return
        if job["failure"] is not None:
            self._respond(422, job["failure"])
            return
        self._respond(200, {"ok": True, "queued": False, "imported": True, **job["result"]})

    @staticmethod
    def _validate_cache_settings(data) -> dict:
        if not isinstance(data, dict):
            raise BridgeRequestError(
                "request_validation", "request_not_object",
                "The cache settings data is invalid.",
                "Update both XIV Instant Edit components and retry.")
        if data.get("schema") != "instant-edit.cache-settings":
            raise BridgeRequestError(
                "request_validation", "unsupported_schema",
                "The cache settings request uses an unsupported format.",
                "Update both XIV Instant Edit components and retry.")
        if data.get("version") != 1:
            raise BridgeRequestError(
                "request_validation", "unsupported_version",
                "The cache settings request uses an unsupported version.",
                "Update both XIV Instant Edit components and retry.")
        directory = _string(data, "cacheDirectory", required=True, max_length=4096).strip()
        if (directory.startswith(("\\\\", "//")) or
                not (Path(directory).is_absolute() or re.match(r"^[A-Za-z]:[\\/]", directory))):
            raise BridgeRequestError(
                "request_validation", "invalid_cache_directory",
                "The cache folder must be a full local path.",
                "Set a full local path for the cache folder in XIV Instant Edit's in-game settings.")
        automatic_cleanup = data.get("automaticCleanup", True)
        if not isinstance(automatic_cleanup, bool):
            raise BridgeRequestError(
                "request_validation", "invalid_automatic_cleanup",
                "automaticCleanup must be true or false.",
                "Update both XIV Instant Edit components and retry.")
        # Older plugins don't send it; the add-on then keeps its current backup days.
        retention = data.get("backupRetentionDays")
        if retention is not None and not valid_backup_retention_days(retention):
            raise BridgeRequestError(
                "request_validation", "invalid_backup_retention",
                "backupRetentionDays must be a whole number of days from 1 to 365.",
                "Update both XIV Instant Edit components and retry.")
        return {**data, "cacheDirectory": directory, "automaticCleanup": automatic_cleanup,
                "backupRetentionDays": retention}

    @staticmethod
    def _validate_import(data) -> dict:
        if not isinstance(data, dict):
            raise BridgeRequestError(
                "request_validation", "request_not_object",
                "The import request data is invalid.",
                "Update both XIV Instant Edit components and retry.")

        import_options = _normalise_import_options(data.get("importOptions"))
        if data.get("schema") != CONTEXT_SCHEMA:
            raise BridgeRequestError(
                "request_validation", "unsupported_schema",
                "The import request uses an unsupported format.",
                "Install matching versions of the Dalamud plugin and Blender add-on.")
        version = data.get("version")
        if isinstance(version, bool) or version not in SUPPORTED_CONTEXT_VERSIONS:
            raise BridgeRequestError(
                "request_validation", "unsupported_version",
                "The import request uses an unsupported version.",
                "Install matching versions of the Dalamud plugin and Blender add-on.")

        # The context's text fields, by wire name; schema was checked above and the numbers below.
        context = {}
        for field in CONTEXT_FIELDS:
            if field.kind is str and field.wire != "schema":
                value = _string(data, field.wire, required=field.required, max_length=field.max_length)
                context[field.wire] = value or context_default(field, context, wire=True)
        plugin_version = _string(data, "pluginVersion", max_length=32)
        file_path = _string(data, "filePath", required=True, max_length=4096)
        source_game_path = context["sourceGamePath"]
        source_kind = context["sourceKind"]
        resolved_game_path = context["resolvedGamePath"]
        destination_state = context["destinationState"]
        managed_destination = context["managedDestination"]
        target_file_path = context["targetFilePath"]
        source_mod_directory = context["sourceModDirectory"]
        source_mod_stable_id = context["sourceModStableId"]
        source_mod_name = context["sourceModName"]
        source_mod_root_path = context["sourceModRootPath"]
        target_relative_path = context["targetRelativePath"]
        target_collection_id = context["targetCollectionId"]
        backup_target_id = context["backupTargetId"]
        backup_directory = context["backupDirectory"]
        preview_manifest_path = _string(data, "previewManifestPath", max_length=4096)
        display_name = _string(data, "displayName", max_length=255)
        if import_options["applyTexturesAndMaterials"] and not preview_manifest_path:
            raise BridgeRequestError(
                "request_validation", "preview_manifest_required",
                "Material previews were requested without preview data.",
                "Regenerate the import preview or disable material previews and retry.")
        if source_kind not in {"mod", "game"} or destination_state not in {"ready", "new_mod_required"}:
            raise BridgeRequestError(
                "request_validation", "invalid_context_state",
                "The import source or destination is invalid.",
                "Refresh the model list and retry with matching plugin and add-on versions.")
        if version == 1 and (source_kind != "mod" or destination_state != "ready"):
            raise BridgeRequestError(
                "request_validation", "unsupported_context_state",
                "This version does not support the requested import context.",
                "Update both XIV Instant Edit components and retry.")
        if source_mod_stable_id:
            try:
                if uuid.UUID(source_mod_stable_id).int == 0:
                    raise ValueError
            except (ValueError, AttributeError, TypeError) as error:
                raise BridgeRequestError(
                    "request_validation", "invalid_mod_identity",
                    "The Penumbra mod ID is invalid.",
                    "Refresh the model list and retry the import.") from error
        if source_kind == "game" and source_mod_stable_id:
            raise BridgeRequestError(
                "request_validation", "unexpected_mod_identity",
                "Game-data imports cannot include a Penumbra mod ID.",
                "Refresh the model list and retry the import.")
        if source_kind == "game" and (
            not is_safe_game_model_path(source_game_path) or
            not is_safe_game_model_path(resolved_game_path)
        ):
            raise BridgeRequestError(
                "request_validation", "invalid_game_model_path",
                "The game-data import contains an invalid model path.",
                "Refresh the on-screen model list and select the model again.")
        if destination_state == "ready" and not all((managed_destination, target_file_path,
                                                       source_mod_directory, source_mod_name)):
            raise BridgeRequestError(
                "request_validation", "missing_penumbra_destination",
                "The import context is missing its Penumbra destination.",
                "Refresh the model list in the plugin and retry the import.")
        if version >= 3 and destination_state == "ready" and (
            len(backup_target_id) != 64
            or any(char not in "0123456789abcdef" for char in backup_target_id)
            or not backup_directory
            or Path(backup_directory).name != backup_target_id
        ):
            raise BridgeRequestError(
                "request_validation", "invalid_backup_target",
                "The import context is missing its backup target.",
                "Update the XIV Instant Edit plugin and Blender add-on, then re-import the model.")
        if destination_state == "new_mod_required" and (
            source_kind != "game" or any((managed_destination, target_file_path,
                                          source_mod_directory, source_mod_name,
                                          source_mod_root_path, target_relative_path))
        ):
            raise BridgeRequestError(
                "request_validation", "invalid_pending_destination",
                "A new game-data import contains unexpected Penumbra destination data.",
                "Update both XIV Instant Edit components and retry.")
        if target_collection_id:
            try:
                if uuid.UUID(target_collection_id).int == 0:
                    raise ValueError
            except (ValueError, AttributeError) as error:
                raise BridgeRequestError(
                    "request_validation", "invalid_collection_id",
                    "The target Penumbra collection ID is invalid.",
                    "Refresh the model list and select the target again.") from error

        callback_port = data.get("callbackPort")
        if isinstance(callback_port, bool) or not isinstance(callback_port, int) or not 1 <= callback_port <= 65535:
            raise BridgeRequestError(
                "request_validation", "invalid_callback_port",
                "The plugin listener port is outside the valid range.",
                "Correct the listener port in XIV Instant Edit settings and retry.")
        object_index = data.get("objectIndex")
        if isinstance(object_index, bool) or not isinstance(object_index, int) or not 0 <= object_index <= 65535:
            raise BridgeRequestError(
                "request_validation", "invalid_object_index",
                "The selected game object index is outside the valid range.",
                "Refresh the on-screen model list and select the object again.")
        resource_manifest_version = data.get("resourceManifestVersion")
        if isinstance(resource_manifest_version, bool) or not isinstance(resource_manifest_version, int):
            raise BridgeRequestError(
                "request_validation", "invalid_resource_manifest_version",
                "The resource data version is invalid.",
                "Update both XIV Instant Edit components and retry.")
        resource_manifest_status = data.get("resourceManifestStatus")
        if resource_manifest_status not in {"capture_failed", "ready"}:
            raise BridgeRequestError(
                "request_validation", "invalid_resource_manifest_status",
                "The resource data status is invalid.",
                "Update both XIV Instant Edit components and retry.")
        expected_manifest_version = 2 if resource_manifest_status == "ready" else 0
        if resource_manifest_version != expected_manifest_version:
            raise BridgeRequestError(
                "request_validation", "resource_manifest_mismatch",
                "The resource data version and status do not match.",
                "Update both XIV Instant Edit components and retry.")
        # Optional: the model's game skeleton. Without it the armature gets placeholder bones.
        skeleton = data.get("skeleton")
        if skeleton is not None:
            from .skeleton import parse_skeleton

            skeleton = parse_skeleton(skeleton).to_payload()
        # Optional: the races a racially scaled model was reshaped between, as "c0201 to c0801".
        try:
            racial_scaling = parse_racial_scaling(data.get("racialScaling"))
        except ValueError as error:
            raise BridgeRequestError(
                "request_validation", "invalid_racial_scaling",
                f"The import's racial scaling is invalid: {error}.",
                "Update both XIV Instant Edit components and retry.") from error
        # Optional: the whole-character send this model belongs to.
        try:
            character = parse_character(data.get("character"))
        except ValueError as error:
            raise BridgeRequestError(
                "request_validation", "invalid_character",
                f"The character import data is invalid: {error}.",
                "Update both XIV Instant Edit components and retry.") from error

        return {
            # skeletonPath is written by stage_skeleton inside the cache job, after this validation; one
            # that arrives in the request would make the queued import read a file the plugin never staged.
            **{key: value for key, value in data.items() if key != "skeletonPath"},
            **context,
            "pluginVersion": plugin_version,
            "filePath": file_path,
            "resourceManifestVersion": resource_manifest_version,
            "resourceManifestStatus": resource_manifest_status,
            "previewManifestPath": preview_manifest_path,
            "callbackPort": callback_port,
            "objectIndex": object_index,
            "name": display_name,
            "importOptions": import_options,
            "skeleton": skeleton,
            "racialScaling": racial_scaling,
            "character": character,
        }


    def _respond(self, status: int, payload: dict) -> None:
        body = json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _respond_bytes(self, status: int, body: bytes) -> None:
        self.send_response(status)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, format: str, *args) -> None:
        pass


class _BridgeServer(ThreadingHTTPServer):
    # With SO_REUSEADDR, Windows lets a second Blender bind the same port without an error, and
    # the plugin then reaches either one. SO_EXCLUSIVEADDRUSE exists only on Windows.
    allow_reuse_address = not hasattr(socket, "SO_EXCLUSIVEADDRUSE")
    allow_reuse_port = False


def start_server(port: int = 42424) -> bool:
    """Starts the HTTP listener that receives import commands from the XIV Instant Edit plugin."""
    global _server, _thread, _port, _server_error, _listener_wanted

    if _server is not None:
        if port == _port:
            return True
        stop_server()
    _listener_wanted = True

    try:
        server = _BridgeServer(("127.0.0.1", port), _ImportHandler)
    except OSError as e:
        _server = None
        _thread = None
        _port = port
        _server_error = str(e)
        _failure(
            500,
            "addon_startup",
            "listener_startup",
            "listener_unavailable",
            "Blender could not start the XIV Instant Edit listener.",
            "Close other programs using that port or choose a different Blender port.",
            endpoint="/startup",
            exception=e,
        )
        print(f"XIV Instant Edit: could not listen on port {port}: {_server_error}")
        return False

    _port   = port
    _server = server
    _server_error = ""
    _thread = threading.Thread(target=_server.serve_forever, daemon=True)
    _thread.start()
    print(f"XIV Instant Edit: listening on port {port}")
    return True


def retry_server() -> bool:
    """Listen on the wanted port if it is free now; return whether this call started the listener.

    start_server already reported why the port was unavailable, so retries stay quiet.
    """
    global _server, _thread, _server_error

    if not _listener_wanted or _server is not None:
        return False
    try:
        server = _BridgeServer(("127.0.0.1", _port), _ImportHandler)
    except OSError as error:
        _server_error = str(error)
        return False
    _server = server
    _server_error = ""
    _thread = threading.Thread(target=_server.serve_forever, daemon=True)
    _thread.start()
    print(f"XIV Instant Edit: listening on port {_port}, which became free")
    return True


def poll_listener() -> float:
    """Timer callback: take over the port once it is free, such as after another Blender closed."""
    try:
        if retry_server():
            props = getattr(bpy.context.scene, "xiv_ie_instant_edit_props", None)
            if props is not None and props.last_status.startswith(LISTENER_UNAVAILABLE):
                props.last_status = f"Listening for the plugin on port {_port} again."
            for window in bpy.context.window_manager.windows:
                for area in window.screen.areas:
                    area.tag_redraw()
    except (AttributeError, ReferenceError, RuntimeError) as error:
        print(f"XIV Instant Edit: could not update the listener status: {sanitize_text(error)}")
    return LISTENER_RETRY_SECONDS


def set_server_port(port: int) -> bool:
    return start_server(port)


def get_server_error() -> str:
    return _server_error


def server_status() -> tuple[bool, int, str]:
    """Return whether the listener runs, its (last requested) port, and the startup error."""
    return _server is not None, _port, _server_error


def stop_server() -> None:
    global _server, _thread, _port, _listener_wanted

    _listener_wanted = False
    if _server is not None:
        try:
            _server.shutdown()
            _server.server_close()
        except Exception:
            pass
        _server = None
        _thread = None
        _port   = 42424


def _set_last_status(text: str) -> None:
    props = getattr(bpy.context.scene, "xiv_ie_instant_edit_props", None)
    if props is not None:
        props.last_status = text


def process_animation_queue() -> None:
    """Key the animations received since the last call. Runs on Blender's main thread."""
    while True:
        try:
            job = _animation_queue.get_nowait()
        except Empty:
            return
        if "read" in job:
            _process_animation_read(job)
            continue
        if "actions" in job:
            _process_animation_actions(job)
            continue
        if "files" in job:
            _process_import_files(job)
            continue
        # Imported per job, not per poll: the animation module needs numpy.
        from .animation import AnimationApplyError, apply_take, summary

        take = job["take"]
        metadata = {
            "pluginVersion": take.plugin_version or "unknown",
            "animationKind": take.kind,
            "bones": len(take.bones),
            "frames": len(take.times),
        }
        try:
            job["result"] = apply_take(take)
            _set_last_status(summary(job["result"]))
        except AnimationApplyError as error:
            job["failure"] = _failure(
                422, "animation_import", "animation_processing", error.code, error.cause, error.remedy,
                endpoint="/animation", metadata=metadata,
            )
            _set_last_status(f"Animation failed: {error.cause}")
        except Exception as error:
            job["failure"] = _failure(
                500, "animation_import", "animation_processing", "animation_processing_failed",
                "Blender encountered an unexpected error while keying the animation.",
                "Check the diagnostic report, then send the animation again.",
                endpoint="/animation", exception=error, metadata=metadata,
            )
            _set_last_status("Animation failed: Blender encountered an unexpected error.")
        finally:
            job["done"].set()


def parse_import_files(body: bytes) -> tuple[list[Path], list[Path | None]]:
    """The files of a /import/files request (local absolute paths of existing model files) and
    beside each the stash folder it came from: an existing folder holding it, else None. A plugin
    from before stashFolders sends none."""
    def refuse(code: str, cause: str) -> BridgeRequestError:
        return BridgeRequestError("request_validation", code, cause, "Update both XIV Instant Edit components and retry.")

    try:
        data = json.loads(body)
    except (UnicodeDecodeError, json.JSONDecodeError, RecursionError) as error:
        raise refuse("invalid_json", "The file import request data could not be read.") from error
    if not isinstance(data, dict) or data.get("schema") != "instant-edit.import-files" or data.get("version") != 1:
        raise refuse("unsupported_schema", "The file import request uses an unsupported format.")
    names = data.get("files")
    if not isinstance(names, list) or not names or len(names) > MAX_IMPORT_FILES:
        raise refuse("invalid_files", f"files must list 1 to {MAX_IMPORT_FILES} paths.")
    files = []
    for name in names:
        if not isinstance(name, str) or not name or len(name) > 4096 or name.replace("/", "\\").startswith("\\\\"):
            raise refuse("invalid_file_path", "Each file must use a full local path.")
        path = Path(name)
        if not path.is_absolute():
            raise refuse("invalid_file_path", "Each file must use a full local path.")
        if path.suffix.casefold() not in IMPORT_FILE_SUFFIXES:
            raise BridgeRequestError(
                "request_validation", "unsupported_file_type", f"{path.name} is not an MDL, FBX, glTF or COLLADA file.",
                "Send only .mdl, .fbx, .gltf, .glb or .dae files.")
        if not path.is_file():
            raise BridgeRequestError(
                "request_validation", "file_not_found", f"{path.name} no longer exists.",
                "Extract the package again, then send the files.")
        files.append(path)
    listed = data.get("stashFolders")
    if listed is None:
        listed = [None] * len(files)
    if not isinstance(listed, list) or len(listed) != len(files) or any(
            folder is not None and not isinstance(folder, str) for folder in listed):
        raise refuse("invalid_stash_folders", "stashFolders must give one folder or null for each file.")
    return files, [_stash_folder(path, folder) for path, folder in zip(files, listed)]


def _stash_folder(file: Path, folder: str | None) -> Path | None:
    """``folder`` as a full path when it is a local folder that holds ``file``; None otherwise."""
    if not folder or len(folder) > 4096 or folder.replace("/", "\\").startswith("\\\\"):
        return None
    try:
        path = Path(folder)
        if not path.is_absolute() or not path.is_dir():
            return None
        path = path.resolve()
        file.resolve().relative_to(path)
    except (OSError, RuntimeError, ValueError):
        return None
    return path


def _push_undo(message: str) -> None:
    """Record an undo step, where Blender has a window to undo in."""
    if bpy.app.background:
        return
    try:
        bpy.ops.ed.undo_push(message=message)
    except RuntimeError as error:
        print(f"XIV Instant Edit: could not record an undo step: {sanitize_text(error)}")


@contextmanager
def _object_mode():
    """Object Mode for an import from the queue, which sets ``imported`` on what this yields once it
    went through. The import then gets an undo step: Blender records none for an operator run from
    Python, so the user's next Ctrl+Z would take the import back too. Last, the object the user
    worked on goes back into the mode it was in, unless the import replaced it."""
    from .ops import _restore_object_state, _snapshot_object_state, _still_exists

    state = _snapshot_object_state(bpy.context)
    _selected, active, mode = state
    if mode != "OBJECT":
        bpy.ops.object.mode_set(mode="OBJECT")
    run = SimpleNamespace(imported=False)
    try:
        yield run
    finally:
        if run.imported:
            _push_undo(IMPORT_UNDO_MESSAGE)
        if mode != "OBJECT" and _still_exists(active):
            try:
                _restore_object_state(bpy.context, state)
            except RuntimeError as error:
                print(f"XIV Instant Edit: could not go back to the mode before the import: {sanitize_text(error)}")
            else:
                if run.imported:
                    # Undoing the first edit made in the mode comes back here, not to Object Mode.
                    _push_undo("Return to Mode")


def _process_import_files(job: dict) -> None:
    """Import loose model files with Simple Import. Runs on Blender's main thread.

    Files of one drive go in one import, so their matching armatures are combined."""
    from ..operators import XIVIE_OT_simple_import

    try:
        by_drive: dict[str, list[Path]] = {}
        for path in job["files"]:
            by_drive.setdefault(path.drive.casefold(), []).append(path)
        messages = []
        warning = False
        with _object_mode() as run:
            before = set(bpy.data.objects)
            imported = False
            for paths in by_drive.values():
                directory = Path(os.path.commonpath([str(path.parent) for path in paths]))
                XIVIE_OT_simple_import.last_report = ("INFO", "")
                try:
                    result = bpy.ops.xiv_ie.simple_import(
                        "EXEC_DEFAULT", directory=str(directory), keep_export_directory=True,
                        files=[{"name": str(path.relative_to(directory))} for path in paths])
                except RuntimeError:
                    # bpy.ops raises when the operator reports an error; its reason is in last_report.
                    if XIVIE_OT_simple_import.last_report[0] != "ERROR":
                        raise
                    result = {"CANCELLED"}
                level, message = XIVIE_OT_simple_import.last_report
                imported = imported or result == {"FINISHED"}
                warning = warning or level != "INFO" or result != {"FINISHED"}
                if message:
                    messages.append(message)
            _record_stash_folders(before, job["files"], job.get("stash_folders") or [])
            run.imported = imported
        message = "; ".join(messages) or "Blender did not import the files."
        if not imported:
            job["failure"] = _failure(
                422, "import_files", "import_processing", "import_cancelled", message,
                "Fix the reported file or scene issue, then send the files again.",
                endpoint="/import/files",
            )
        else:
            job["result"] = {"message": message, "warning": warning}
        _set_last_status(message)
    except Exception as error:
        job["failure"] = _failure(
            500, "import_files", "import_processing", "import_processing_failed",
            "Blender encountered an unexpected error while importing the files.",
            "Check the diagnostic report, then send the files again.",
            endpoint="/import/files", exception=error,
        )
    finally:
        job["done"].set()


def _record_stash_folders(before: set, files: list[Path], folders: list) -> None:
    """Records on each mesh the import made the stash folder its file came from, where Save to
    Stash saves it back (instant_edit.stash.target_folder)."""
    by_file = {str(file.resolve()).casefold(): folder for file, folder in zip(files, folders) if folder is not None}
    if not by_file:
        return
    for obj in bpy.data.objects:
        if obj in before or obj.type != "MESH":
            continue
        source = obj.get("instant_edit_source_file")
        folder = by_file.get(source.casefold()) if isinstance(source, str) else None
        if folder is not None:
            obj["instant_edit_stash_folder"] = str(folder)


def _process_animation_read(job: dict) -> None:
    """Read one armature's motion for the plugin. Runs on Blender's main thread."""
    if job["abandoned"]:
        # The plugin stopped waiting; reading now would only freeze Blender for nobody.
        job["done"].set()
        return
    from .animation import AnimationApplyError
    from .animation_read import read_motion

    request = job["read"]
    metadata = {
        "pluginVersion": request.plugin_version or "unknown",
        "bones": len(request.skeleton.bones),
        "rate": request.rate,
    }
    try:
        summary, body = read_motion(request)
        job["result"], job["body"] = summary, body
        _set_last_status(f'Motion read: "{summary["action"]}" from "{summary["armature"]}"')
    except AnimationApplyError as error:
        job["failure"] = _failure(
            422, "animation_read", "animation_processing", error.code, error.cause, error.remedy,
            endpoint="/animation/read", metadata=metadata,
        )
        _set_last_status(f"Motion read failed: {error.cause}")
    except Exception as error:
        job["failure"] = _failure(
            500, "animation_read", "animation_processing", "animation_read_failed",
            "Blender encountered an unexpected error while reading the animation.",
            "Check the diagnostic report, then read the animation again.",
            endpoint="/animation/read", exception=error, metadata=metadata,
        )
        _set_last_status("Motion read failed: Blender encountered an unexpected error.")
    finally:
        job["done"].set()


def _process_animation_actions(job: dict) -> None:
    """List the armature's actions for the plugin's picker. Runs on Blender's main thread."""
    if job["abandoned"]:
        job["done"].set()
        return
    from .animation import AnimationApplyError
    from .animation_read import list_actions

    request = job["actions"]
    metadata = {"pluginVersion": request.plugin_version or "unknown"}
    try:
        job["result"] = list_actions(request)
    except AnimationApplyError as error:
        job["failure"] = _failure(
            422, "animation_actions", "animation_processing", error.code, error.cause, error.remedy,
            endpoint="/animation/actions", metadata=metadata,
        )
    except Exception as error:
        job["failure"] = _failure(
            500, "animation_actions", "animation_processing", "animation_actions_failed",
            "Blender encountered an unexpected error while listing the animations.",
            "Check the diagnostic report, then try again.",
            endpoint="/animation/actions", exception=error, metadata=metadata,
        )
    finally:
        job["done"].set()


def _import_operator_context(data: dict) -> dict:
    """The import operator's context properties (named as in CONTEXT_FIELDS) from a validated request."""
    values = {}
    for field in CONTEXT_FIELDS:
        value = data.get(field.wire)
        if value is None or value == "":
            value = context_default(field, data, wire=True)
        values[field.name] = int(value) if field.kind is int else value
    return values


def _run_queued_import(data: dict) -> None:
    """Run one queued import through the import operator; the plugin hears how it went."""
    from .ops import InstantImport

    try:
        with _object_mode() as run:
            result = bpy.ops.xiv_ie.instant_import(
                "EXEC_DEFAULT",
                **_import_operator_context(data),
                file_path=data.get("filePath", ""),
                object_index=int(data.get("objectIndex", -1)),
                import_name=data.get("name", ""),
                armature_mode=data.get("importOptions", {}).get("armatureMode", "generated"),
                armature_target=data.get("importOptions", {}).get("targetObject", "Skeleton"),
                apply_textures_and_materials=data.get("importOptions", {}).get("applyTexturesAndMaterials", False),
                preview_manifest_path=data.get("previewManifestPath", ""),
                skeleton_path=data.get("skeletonPath", ""),
                racial_scaling=data.get("racialScaling") or "",
                character=character_property(data.get("character")),
                cache_job_directory=data.get("cacheJobDirectory", ""),
            )
            run.imported = result == {"FINISHED"}
        if result != {"FINISHED"}:
            props = getattr(bpy.context.scene, "xiv_ie_instant_edit_props", None)
            reported = getattr(props, "last_status", "") if props is not None else ""
            cause = reported.removeprefix("Import failed:").strip() or \
                "Blender cancelled the model import."
            failure = _failure(
                None, "import", "import_processing", "import_cancelled",
                cause,
                "Fix the reported Blender scene or model issue, then retry the import.",
                endpoint="/import/status",
                metadata={
                    **_request_metadata(data),
                    "operatorResult": ",".join(sorted(result)),
                },
            )
            _notify_import_failure(data, failure)
        else:
            _notify_import_finished(data, InstantImport.last_skipped_parts)
    except Exception as e:
        failure = _failure(
            None, "import", "import_processing", "import_processing_failed",
            "Blender encountered an unexpected error while importing the model.",
            "Check the diagnostic report, fix the model or scene issue, and retry.",
            endpoint="/import/status", exception=e,
            metadata=_request_metadata(data),
        )
        _notify_import_failure(data, failure)
    finally:
        _release_import_job(data)
        _import_queue.task_done()


# An import of a character send waiting for the user's answer, with when it started waiting.
_held_import: tuple[dict, float] | None = None
# Sends the user was asked about; the question is asked once per send.
_asked_sends: set[str] = set()
REPLACE_ANSWER_SECONDS = 300


def _ask_replace(send_id: str) -> bool:
    """Open the confirmation; False when there is no window to open it in."""
    windows = list(bpy.context.window_manager.windows)
    if not windows:
        return False
    try:
        with bpy.context.temp_override(window=windows[0], screen=windows[0].screen):
            bpy.ops.xiv_ie.confirm_replace_send("INVOKE_DEFAULT", send_id=send_id)
    except Exception as error:
        print(f"XIV Instant Edit: could not ask whether to replace the previous send: {sanitize_text(error)}")
        return False
    return True


def _replace_answer(data: dict) -> bool | None:
    """Whether a queued import may run: True to run, False to refuse it (the user kept the
    previous send of the character), None to wait for the user's answer. A new send of a character
    whose previous send has edited meshes asks first (see character.edited_in_previous). No answer
    within REPLACE_ANSWER_SECONDS (the popup closed or left alone) keeps the previous send: that
    counts as the send's answer, so all of its models are refused. No window to ask in replaces it
    as sends always did."""
    if not data.get("character"):
        return True
    send_id = data["character"].get("sendId", "")
    decision = character_send.replace_decision(send_id)
    if decision is not None:
        return decision
    held = _held_import
    if held is not None and held[0] is data:
        if time.monotonic() - held[1] < REPLACE_ANSWER_SECONDS:
            return None
        character_send.decide_replace(send_id, False)
        return False
    if send_id in _asked_sends:
        return True
    try:
        character = character_send.from_property(character_property(data["character"]))
        edited = character_send.edited_in_previous(bpy.context.scene, character)
    except Exception as error:
        print(f"XIV Instant Edit: could not compare the previous send with its import: {sanitize_text(error)}")
        return True
    if not edited:
        return True
    _asked_sends.add(send_id)
    return None if _ask_replace(send_id) else True


def _refuse_queued_import(data: dict) -> None:
    """Drop a queued import because the user kept the character's previous send."""
    try:
        cause = "The previous send of this character was kept."
        _set_last_status(f"Import cancelled: {cause}")
        _notify_import_failure(data, _failure(
            None, "import", "import_processing", "import_cancelled", cause,
            "Send the character again and choose Replace to discard the edits.",
            endpoint="/import/status", metadata=_request_metadata(data)))
    finally:
        _release_import_job(data)
        _import_queue.task_done()


def poll_import_queue() -> float:
    """Timer callback that runs pending imports on Blender's main thread, one per call.

    The next import follows at once, but Blender redraws in between, so the models of a character
    send appear one by one instead of after one long freeze. Animations are keyed once no import
    is left, so an animation sent after its models, such as a character send's pose, finds their
    armature. Everything waits while an export takes its steps, which hold on to the scene."""
    from . import steps

    global _held_import
    if steps.running():
        return IMPORT_POLL_SECONDS
    try:
        if _held_import is not None:
            data = _held_import[0]
        else:
            try:
                data = _import_queue.get_nowait()
            except Empty:
                process_animation_queue()
                return IMPORT_POLL_SECONDS
        answer = _replace_answer(data)
        if answer is None:
            if _held_import is None:
                _held_import = (data, time.monotonic())
            return IMPORT_POLL_SECONDS
        _held_import = None
        if answer:
            _run_queued_import(data)
        else:
            _refuse_queued_import(data)
        return NEXT_IMPORT_SECONDS
    except Exception as e:
        _failure(
            None, "import", "queueing", "import_queue_processing_failed",
            "Blender could not process the XIV Instant Edit import queue.",
            "Restart Blender and retry the import.",
            endpoint="/import/status", exception=e,
            metadata={"exceptionMessage": sanitize_text(e)},
        )

    return IMPORT_POLL_SECONDS
