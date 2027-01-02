#!/usr/bin/env python3
"""Merge qBitrr OpenAPI pin into docs/assets/openapi.json with Torrentarr extensions."""
from __future__ import annotations

import json
from pathlib import Path
import os
import sys
import urllib.request
from copy import deepcopy
from openapi_status import STATUS_SCHEMA
from openapi_statistics import EXTENSION_PATHS as STATISTICS_PATHS, apply as apply_statistics
from openapi_web_auth import apply as apply_web_auth
from openapi_maintenance import apply as apply_maintenance
from openapi_tag_migration import apply as apply_tag_migration
from openapi_roadmap import apply as apply_roadmap

QBITRR_REF = os.environ.get("QBITRR_OPENAPI_REF", "v5.14.6-1")
OUT_PATH = "docs/assets/openapi.json"

EXTENSION_PATHS = {
    "/api/qbit/categories": {
        "get": {
            "summary": "qBittorrent managed categories (/api)",
            "tags": ["WebUI"],
            "security": [{"bearerAuth": []}],
            "responses": {
                "200": {
                    "description": "OK",
                    "content": {
                        "application/json": {
                            "schema": {"type": "object", "additionalProperties": True}
                        }
                    },
                },
                "401": {"$ref": "#/components/responses/Unauthorized"},
            },
        }
    },
    "/web/torrents/distribution": {
        "get": {
            "summary": "Torrent distribution by category (/web)",
            "tags": ["WebUI"],
            "security": [{"bearerAuth": []}],
            "responses": {
                "200": {
                    "description": "OK",
                    "content": {
                        "application/json": {
                            "schema": {"type": "object", "additionalProperties": True}
                        }
                    },
                },
                "401": {"$ref": "#/components/responses/Unauthorized"},
            },
        }
    },
    "/web/lidarr/{category}/tracks": {
        "get": {
            "summary": "Lidarr tracks browse (/web)",
            "tags": ["WebUI"],
            "parameters": [
                {"name": "category", "in": "path", "required": True, "schema": {"type": "string"}},
                {"name": "q", "in": "query", "schema": {"type": "string"}},
                {"name": "page", "in": "query", "schema": {"type": "integer"}},
                {"name": "page_size", "in": "query", "schema": {"type": "integer"}},
            ],
            "security": [{"bearerAuth": []}],
            "responses": {
                "200": {
                    "description": "OK",
                    "content": {
                        "application/json": {
                            "schema": {"type": "object", "additionalProperties": True}
                        }
                    },
                },
                "401": {"$ref": "#/components/responses/Unauthorized"},
            },
        }
    },
    "/api/lidarr/{category}/tracks": {
        "get": {
            "summary": "Lidarr tracks browse (/api)",
            "tags": ["WebUI"],
            "parameters": [
                {"name": "category", "in": "path", "required": True, "schema": {"type": "string"}},
                {"name": "q", "in": "query", "schema": {"type": "string"}},
                {"name": "page", "in": "query", "schema": {"type": "integer"}},
                {"name": "page_size", "in": "query", "schema": {"type": "integer"}},
            ],
            "security": [{"bearerAuth": []}],
            "responses": {
                "200": {
                    "description": "OK",
                    "content": {
                        "application/json": {
                            "schema": {"type": "object", "additionalProperties": True}
                        }
                    },
                },
                "401": {"$ref": "#/components/responses/Unauthorized"},
            },
        }
    },
    "/web/arr/{category}/open/{kind}/{entryId}": {
        "get": {
            "summary": "Redirect to Arr UI for movie/series/artist/author (/web)",
            "tags": ["WebUI"],
            "parameters": [
                {"name": "category", "in": "path", "required": True, "schema": {"type": "string"}},
                {"name": "kind", "in": "path", "required": True, "schema": {"type": "string"}},
                {"name": "entryId", "in": "path", "required": True, "schema": {"type": "integer"}},
            ],
            "security": [{"bearerAuth": []}],
            "responses": {
                "302": {"description": "Redirect to Arr"},
                "404": {"description": "Not found"},
                "401": {"$ref": "#/components/responses/Unauthorized"},
            },
        }
    },
    "/api/arr/{category}/open/{kind}/{entryId}": {
        "get": {
            "summary": "Redirect to Arr UI for movie/series/artist/author (/api)",
            "tags": ["WebUI"],
            "parameters": [
                {"name": "category", "in": "path", "required": True, "schema": {"type": "string"}},
                {"name": "kind", "in": "path", "required": True, "schema": {"type": "string"}},
                {"name": "entryId", "in": "path", "required": True, "schema": {"type": "integer"}},
            ],
            "security": [{"bearerAuth": []}],
            "responses": {
                "302": {"description": "Redirect to Arr"},
                "404": {"description": "Not found"},
                "401": {"$ref": "#/components/responses/Unauthorized"},
            },
        }
    },
}





def main() -> int:
    url = f"https://raw.githubusercontent.com/Feramance/qBitrr/{QBITRR_REF}/qBitrr/openapi.json"
    with urllib.request.urlopen(url) as resp:
        spec = json.load(resp)

    current_path = Path(OUT_PATH)
    if current_path.exists():
        current = json.loads(current_path.read_text())
        spec["paths"].update({path: value for path, value in current["paths"].items() if "/issues" in path})
        spec["components"]["schemas"].update({name: value for name, value in current["components"]["schemas"].items() if "Issue" in name})

    spec = deepcopy(spec)
    spec["info"] = {
        "title": "Torrentarr API",
        "version": "v1",
        "description": (
            "API for qBittorrent + Arr automation (Torrentarr — C# port of qBitrr). "
            f"Aligned with qBitrr {QBITRR_REF}. When WebUI.AuthDisabled is false, most routes "
            "require a Bearer token (WebUI.Token) or a valid browser session after login. "
            "Interactive docs: GET /web/docs or GET /api/docs."
        ),
    }
    spec["paths"].update(EXTENSION_PATHS)
    spec["components"]["schemas"]["ConfigUpdateResponse"]["properties"]["restartRequirements"] = {
        "type": "array", "items": {"type": "object", "properties": {
            key: {"type": "string"} for key in ("component", "category", "kind")
        }, "required": ["component", "category", "kind"]}
    }
    spec["components"]["schemas"]["ConfigUpdateResponse"]["properties"]["warning"] = {
        "type": "string", "nullable": True,
        "description": "Configuration was saved, but client or worker activation failed."
    }
    for path in ("/web/config", "/api/config"):
        spec["paths"][path]["post"]["responses"]["409"] = {
            "description": "Configuration is busy or an interrupted rename requires recovery."
        }
    for prefix in ("/web", "/api"):
        for route in ("/arr/{section}/restart", "/processes/{category}/{kind}/restart", "/processes/restart_all", "/arr/rebuild"):
            spec["paths"][prefix + route]["post"]["responses"]["409"] = {
                "description": "Host shutdown or worker suspension is in progress; worker restart deferred."
            }
    for path in ("/web/status", "/api/status"):
        operation = spec["paths"][path]["get"]
        operation["description"] = "All clients are equal. Read qbitInstances by instance name; the legacy qbit field has been removed."
        operation["responses"]["200"]["content"]["application/json"]["schema"] = deepcopy(STATUS_SCHEMA)

    apply_maintenance(spec)
    apply_tag_migration(spec)
    apply_statistics(spec)
    apply_roadmap(spec)
    apply_web_auth(spec)

    for prefix in ("/web", "/api"):
        for route in ("radarr/{category}/movies", "sonarr/{category}/series", "lidarr/{category}/albums",
                      "lidarr/{category}/artists", "lidarr/{category}/tracks", "readarr/{category}/authors"):
            for parameter in spec["paths"][f"{prefix}/{route}"]["get"]["parameters"]:
                if parameter["name"] in ("page_size", "pageSize"):
                    parameter["description"] = "Defaults to 50; clamped to 1–1000."

    out = sys.argv[1] if len(sys.argv) > 1 else OUT_PATH
    with open(out, "w", encoding="utf-8") as f:
        json.dump(spec, f, indent=2, sort_keys=True)
        f.write("\n")

    print(f"Wrote {len(spec['paths'])} paths to {out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
