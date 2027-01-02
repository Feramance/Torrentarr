#!/usr/bin/env python3
"""Compare Torrentarr's OpenAPI contract with a pinned qBitrr specification."""

from __future__ import annotations

import json
import sys
from copy import deepcopy
from openapi_status import STATUS_SCHEMA
from openapi_roadmap import EXTENSION_PATHS as ROADMAP_PATHS
from openapi_statistics import EXTENSION_PATHS as STATISTICS_PATHS, apply as apply_statistics
from openapi_web_auth import apply as apply_web_auth
from openapi_maintenance import EXTENSION_PATHS as MAINTENANCE_PATHS, apply as apply_maintenance
from openapi_tag_migration import EXTENSION_PATHS as TAG_MIGRATION_PATHS
from pathlib import Path
from typing import Any

HTTP_METHODS = {"get", "put", "post", "delete", "patch", "head", "options", "trace"}
TORRENTARR_EXTENSIONS = ROADMAP_PATHS | STATISTICS_PATHS | MAINTENANCE_PATHS | TAG_MIGRATION_PATHS | {f"{prefix}/issues{suffix}" for prefix in ("/web", "/api") for suffix in ("", "/summary", "/{id}", "/{id}/dismissal")} | {
    "/api/arr/{category}/open/{kind}/{entryId}",
    "/api/lidarr/{category}/tracks",
    "/api/qbit/categories",
    "/web/arr/{category}/open/{kind}/{entryId}",
    "/web/lidarr/{category}/tracks",
    "/web/torrents/distribution",
}


def load(path: str) -> dict:
    with Path(path).open(encoding="utf-8") as stream:
        return json.load(stream)


def parameters(spec: dict, path_item: dict, operation: dict) -> dict[tuple[str, str], dict]:
    result: dict[tuple[str, str], dict] = {}
    for parameter in [*path_item.get("parameters", []), *operation.get("parameters", [])]:
        if "$ref" in parameter:
            prefix = "#/components/parameters/"
            if parameter["$ref"].startswith(prefix):
                parameter = spec.get("components", {}).get("parameters", {}).get(parameter["$ref"][len(prefix):], {})
        if parameter.get("in") and parameter.get("name"):
            result[(parameter["in"], parameter["name"])] = parameter
    return result


def resolve_local_refs(spec: dict, value: Any, stack: tuple[str, ...] = ()) -> Any:
    """Resolve local OpenAPI references so payload schemas can be compared by value."""
    if isinstance(value, list):
        return [resolve_local_refs(spec, item, stack) for item in value]
    if not isinstance(value, dict):
        return value

    reference = value.get("$ref")
    if isinstance(reference, str) and reference.startswith("#/"):
        if reference in stack:
            return {"$recursiveRef": len(stack) - stack.index(reference)}
        target: Any = spec
        try:
            for segment in reference[2:].split("/"):
                segment = segment.replace("~1", "/").replace("~0", "~")
                target = target[segment]
        except (KeyError, TypeError):
            return deepcopy(value)
        resolved = resolve_local_refs(spec, target, (*stack, reference))
        siblings = {key: item for key, item in value.items() if key != "$ref"}
        if siblings and isinstance(resolved, dict):
            return {**resolved, **resolve_local_refs(spec, siblings, stack)}
        return resolved

    return {key: resolve_local_refs(spec, item, stack) for key, item in value.items()}


def content(spec: dict, container: dict) -> dict:
    resolved = resolve_local_refs(spec, container)
    return resolved.get("content", {}) if isinstance(resolved, dict) else {}


def normalize_schema(value: Any) -> Any:
    """Normalize unordered schema keywords without rewriting literal values."""
    if not isinstance(value, dict):
        return value

    normalized = deepcopy(value)
    if isinstance(normalized.get("required"), list):
        normalized["required"] = sorted(normalized["required"])
    if isinstance(normalized.get("enum"), list):
        normalized["enum"] = sorted(
            normalized["enum"],
            key=lambda item: json.dumps(item, sort_keys=True, separators=(",", ":")),
        )

    for key in ("items", "additionalProperties", "not", "if", "then", "else", "contains"):
        if isinstance(normalized.get(key), dict):
            normalized[key] = normalize_schema(normalized[key])
    for key in ("allOf", "anyOf", "oneOf", "prefixItems"):
        if isinstance(normalized.get(key), list):
            normalized[key] = [normalize_schema(item) for item in normalized[key]]
    for key in ("properties", "patternProperties", "dependentSchemas"):
        if isinstance(normalized.get(key), dict):
            normalized[key] = {
                name: normalize_schema(schema) for name, schema in normalized[key].items()
            }

    return normalized


def normalized_security(spec: dict, operation: dict) -> list[dict]:
    """Return effective security requirements with order-insensitive alternatives and scopes."""
    security = operation["security"] if "security" in operation else spec.get("security", [])
    normalized = [
        {name: sorted(scopes) for name, scopes in requirement.items()}
        for requirement in security
    ]
    return sorted(normalized, key=lambda item: json.dumps(item, sort_keys=True, separators=(",", ":")))


def referenced_security_schemes(spec: dict, operation: dict) -> dict[str, Any]:
    """Resolve definitions for schemes used by the operation's effective requirements."""
    scheme_names = {
        name
        for requirement in normalized_security(spec, operation)
        for name in requirement
    }
    definitions = spec.get("components", {}).get("securitySchemes", {})
    return {
        name: resolve_local_refs(spec, definitions.get(name))
        for name in sorted(scheme_names)
    }


def resolved_schema(spec: dict, container: dict) -> Any:
    return normalize_schema(resolve_local_refs(spec, container.get("schema")))


def normalized_parameter_serialization(parameter: dict) -> dict[str, Any]:
    """Return effective Parameter Object wire-serialization settings."""
    location = parameter.get("in")
    default_style = "form" if location in {"query", "cookie"} else "simple"
    style = parameter.get("style", default_style)
    return {
        "style": style,
        "explode": parameter.get("explode", style == "form"),
        "allowReserved": parameter.get("allowReserved", False) if location == "query" else False,
        "allowEmptyValue": parameter.get("allowEmptyValue", False) if location == "query" else False,
    }


def compare_content_schemas(
    errors: list[str],
    torrentarr_spec: dict,
    torrentarr_container: dict,
    qbitrr_spec: dict,
    qbitrr_container: dict,
    context: str,
    missing_media_message: str,
) -> None:
    qb_content = content(qbitrr_spec, qbitrr_container)
    ta_content = content(torrentarr_spec, torrentarr_container)
    for media in sorted(set(qb_content) - set(ta_content)):
        errors.append(missing_media_message.format(media=media))
    for media in sorted(set(qb_content) & set(ta_content)):
        qb_schema = resolved_schema(qbitrr_spec, qb_content[media])
        ta_schema = resolved_schema(torrentarr_spec, ta_content[media])
        if (context in {"response 200 on GET /web/status", "response 200 on GET /api/status"}
                and media == "application/json" and qb_schema == {"type": "object", "additionalProperties": True}
                and ta_schema == normalize_schema(STATUS_SCHEMA)):
            continue  # Intentional removal of the upstream single-client status field.
        if (context in {"response 200 on POST /web/config", "response 200 on POST /api/config"}
                and media == "application/json" and "warning" not in qb_schema.get("properties", {})
                and isinstance(ta_schema.get("properties", {}).get("warning"), dict)
                and {key: value for key, value in ta_schema.get("properties", {}).get("warning", {}).items()
                     if key != "description"} == {"type": "string", "nullable": True}
                and "warning" not in ta_schema.get("required", [])):
            ta_schema["properties"].pop("warning")  # Optional activation warning preserves the upstream payload.
        if (context in {"response 200 on POST /api/config", "response 200 on POST /web/config"}
                and media == "application/json" and "restartRequirements" not in qb_schema.get("properties", {})
                and ta_schema.get("properties", {}).get("restartRequirements") == {
                    "type": "array", "items": {"type": "object", "properties": {
                        key: {"type": "string"} for key in ("component", "category", "kind")
                    }, "required": ["category", "component", "kind"]}}
                and "restartRequirements" not in ta_schema.get("required", [])):
            ta_schema["properties"].pop("restartRequirements")
        if qb_schema != ta_schema:
            errors.append(f"{context} schema differs for {media}")


def response_headers(spec: dict, response: dict) -> dict[str, dict]:
    """Return resolved response headers keyed case-insensitively."""
    resolved = resolve_local_refs(spec, response)
    if not isinstance(resolved, dict):
        return {}
    return {
        name.lower(): resolve_local_refs(spec, header)
        for name, header in resolved.get("headers", {}).items()
    }


def compare_response_headers(
    errors: list[str],
    torrentarr_spec: dict,
    torrentarr_response: dict,
    qbitrr_spec: dict,
    qbitrr_response: dict,
    context: str,
) -> None:
    qb_headers = response_headers(qbitrr_spec, qbitrr_response)
    ta_headers = response_headers(torrentarr_spec, torrentarr_response)
    for name in sorted(set(qb_headers) - set(ta_headers)):
        errors.append(f"missing response header {name} on {context}")
    for name in sorted(set(qb_headers) & set(ta_headers)):
        qb_header = qb_headers[name]
        ta_header = ta_headers[name]
        if qb_header.get("required", False) != ta_header.get("required", False):
            errors.append(f"response header {name} requiredness differs on {context}")
        qb_content = content(qbitrr_spec, qb_header)
        ta_content = content(torrentarr_spec, ta_header)
        header_context = f"response header {name} on {context}"
        if bool(qb_content) != bool(ta_content):
            errors.append(f"{header_context} representation differs")
        elif qb_content:
            compare_content_schemas(
                errors,
                torrentarr_spec,
                ta_header,
                qbitrr_spec,
                qb_header,
                header_context,
                f"{header_context} is missing media type {{media}}",
            )
        else:
            qb_serialization = {
                "style": qb_header.get("style", "simple"),
                "explode": qb_header.get("explode", False),
            }
            ta_serialization = {
                "style": ta_header.get("style", "simple"),
                "explode": ta_header.get("explode", False),
            }
            if qb_serialization != ta_serialization:
                errors.append(f"{header_context} serialization differs")
            if resolved_schema(qbitrr_spec, qb_header) != resolved_schema(
                torrentarr_spec, ta_header
            ):
                errors.append(f"{header_context} schema differs")


def compare(torrentarr: dict, qbitrr: dict, allowed_extensions: set[str] | None = None) -> list[str]:
    errors: list[str] = []
    allowed_extensions = TORRENTARR_EXTENSIONS if allowed_extensions is None else allowed_extensions
    ta_paths = torrentarr.get("paths", {})
    qb_paths = qbitrr.get("paths", {})
    errors.extend(f"missing path {path}" for path in sorted(set(qb_paths) - set(ta_paths)))
    errors.extend(
        f"undocumented Torrentarr extension {path}"
        for path in sorted(set(ta_paths) - set(qb_paths) - allowed_extensions)
    )
    errors.extend(
        f"stale extension allowlist entry {path}"
        for path in sorted(allowed_extensions - (set(ta_paths) - set(qb_paths)))
    )

    for path in sorted(set(qb_paths) & set(ta_paths)):
        qb_item = qb_paths[path]
        ta_item = ta_paths[path]
        for method in sorted(HTTP_METHODS & set(qb_item)):
            if method not in ta_item:
                errors.append(f"missing operation {method.upper()} {path}")
                continue
            qb_operation = qb_item[method]
            ta_operation = ta_item[method]
            qb_security = normalized_security(qbitrr, qb_operation)
            ta_security = normalized_security(torrentarr, ta_operation)
            if qb_security != ta_security:
                errors.append(f"security differs on {method.upper()} {path}")
            elif referenced_security_schemes(
                qbitrr, qb_operation
            ) != referenced_security_schemes(torrentarr, ta_operation):
                errors.append(f"security scheme definitions differ on {method.upper()} {path}")
            qb_parameters = parameters(qbitrr, qb_item, qb_operation)
            ta_parameters = parameters(torrentarr, ta_item, ta_operation)
            for key, required_parameter in qb_parameters.items():
                if key not in ta_parameters:
                    errors.append(f"missing parameter {key[0]}:{key[1]} on {method.upper()} {path}")
                    continue

                torrentarr_parameter = ta_parameters[key]
                if required_parameter.get("required", False) != torrentarr_parameter.get("required", False):
                    errors.append(f"parameter {key[0]}:{key[1]} requiredness differs on {method.upper()} {path}")
                qb_content = content(qbitrr, required_parameter)
                ta_content = content(torrentarr, torrentarr_parameter)
                parameter_context = f"parameter {key[0]}:{key[1]} on {method.upper()} {path}"
                if bool(qb_content) != bool(ta_content):
                    errors.append(f"{parameter_context} representation differs")
                elif qb_content:
                    compare_content_schemas(
                        errors,
                        torrentarr,
                        torrentarr_parameter,
                        qbitrr,
                        required_parameter,
                        parameter_context,
                        f"{parameter_context} is missing media type {{media}}",
                    )
                else:
                    qb_serialization = normalized_parameter_serialization(required_parameter)
                    ta_serialization = normalized_parameter_serialization(torrentarr_parameter)
                    if qb_serialization != ta_serialization:
                        errors.append(f"{parameter_context} serialization differs")
                    qb_schema = resolved_schema(qbitrr, required_parameter)
                    ta_schema = resolved_schema(torrentarr, torrentarr_parameter)
                    if qb_schema != ta_schema:
                        errors.append(f"parameter {key[0]}:{key[1]} schema differs on {method.upper()} {path}")
            for key in sorted(set(ta_parameters) - set(qb_parameters)):
                if ta_parameters[key].get("required", False):
                    errors.append(
                        f"unexpected required parameter {key[0]}:{key[1]} on {method.upper()} {path}"
                    )

            qb_request = qb_operation.get("requestBody")
            ta_request = ta_operation.get("requestBody")
            resolved_qb_request = resolve_local_refs(qbitrr, qb_request) if qb_request is not None else None
            resolved_ta_request = resolve_local_refs(torrentarr, ta_request) if ta_request is not None else None
            qb_required = isinstance(resolved_qb_request, dict) and resolved_qb_request.get("required", False)
            ta_required = isinstance(resolved_ta_request, dict) and resolved_ta_request.get("required", False)
            if qb_request is not None:
                if ta_request is None:
                    errors.append(f"missing request body on {method.upper()} {path}")
                else:
                    compare_content_schemas(
                        errors,
                        torrentarr,
                        ta_request,
                        qbitrr,
                        qb_request,
                        f"request body on {method.upper()} {path}",
                        f"missing request body media {{media}} on {method.upper()} {path}",
                    )
            if qb_required != ta_required:
                errors.append(f"request body requiredness differs on {method.upper()} {path}")

            qb_responses = qb_operation.get("responses", {})
            ta_responses = ta_operation.get("responses", {})
            for status, qb_response in qb_responses.items():
                if status not in ta_responses:
                    errors.append(f"missing response {status} on {method.upper()} {path}")
                    continue
                compare_content_schemas(
                    errors,
                    torrentarr,
                    ta_responses[status],
                    qbitrr,
                    qb_response,
                    f"response {status} on {method.upper()} {path}",
                    f"missing response media {status}:{{media}} on {method.upper()} {path}",
                )
                compare_response_headers(
                    errors,
                    torrentarr,
                    ta_responses[status],
                    qbitrr,
                    qb_response,
                    f"response {status} on {method.upper()} {path}",
                )
    return errors


def maintenance_drift(document: dict) -> list[str]:
    expected = {"paths": {}}
    apply_maintenance(expected)
    errors = []
    for name, schema in expected['components']['schemas'].items():
        if document.get('components', {}).get('schemas', {}).get(name) != schema:
            errors.append(f"generated maintenance schema differs: {name}")
    for path, operations in expected['paths'].items():
        if document.get('paths', {}).get(path) != operations:
            errors.append(f"generated maintenance operation differs: {path}")
    return errors


def statistics_drift(document: dict) -> list[str]:
    expected = {"paths": {}}
    apply_statistics(expected)
    return [f"generated statistics operation differs: {path}"
            for path, operations in expected['paths'].items()
            if document.get('paths', {}).get(path) != operations]


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        print(f"usage: {argv[0]} TORRENTARR_SPEC QBITRR_SPEC", file=sys.stderr)
        return 2
    try:
        torrentarr = load(argv[1])
        qbitrr = load(argv[2])
        apply_web_auth(qbitrr)
        errors = compare(torrentarr, qbitrr) + maintenance_drift(torrentarr) + statistics_drift(torrentarr)
    except (OSError, ValueError, TypeError, KeyError) as error:
        print(f"OpenAPI comparison could not run: {error}", file=sys.stderr)
        return 2
    if errors:
        print(f"OpenAPI parity failed with {len(errors)} difference(s):")
        for error in errors:
            print(f"  - {error}")
        return 1
    operations = sum(len(HTTP_METHODS & set(item)) for item in qbitrr.get("paths", {}).values())
    print(f"OK: Torrentarr covers {len(qbitrr.get('paths', {}))} qBitrr paths and {operations} operations.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
