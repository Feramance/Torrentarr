"""WebUI and API operations for the confirmed torrent tag migration."""

EXTENSION_PATHS = {f"{prefix}/torrent-tag-migration" for prefix in ("/web", "/api")}


def apply(spec):
    def array(items):
        return {"type": "array", "items": items}

    def ref(name):
        return {"$ref": f"#/components/schemas/{name}"}

    def obj(**properties):
        return {"type": "object", "properties": properties, "required": list(properties)}

    def json_content(schema):
        return {"application/json": {"schema": schema}}

    string = {"type": "string"}
    count = {"type": "integer", "minimum": 0}
    clients = array(ref("TagMigrationClient"))
    spec["components"]["schemas"].update({
        "TagMigrationClient": obj(clientId=string, legacyTags=array(string)),
        "TagMigrationStatus": obj(clients=clients, unavailableClients=array(string)),
        "TagMigrationRequest": obj(clients=clients),
        "TagMigrationResult": obj(clientId=string, tagsMigrated=count, torrentsUpdated=count,
                                  error={"type": "string", "nullable": True}),
    })
    for path in EXTENSION_PATHS:
        operations = {}
        for method, summary, response in (
            ("get", "Detect qBitrr tags on torrent clients", ref("TagMigrationStatus")),
            ("post", "Migrate confirmed qBitrr tags", array(ref("TagMigrationResult"))),
        ):
            op = {
                "summary": summary,
                "tags": ["WebUI"],
                "responses": {
                    "200": {"description": "OK", "content": json_content(response)},
                    "401": {"$ref": "#/components/responses/Unauthorized"},
                },
            }
            if path.startswith("/api/"):
                op["security"] = [{"bearerAuth": []}]
            if method == "post":
                op["requestBody"] = {"required": True, "content": json_content(ref("TagMigrationRequest"))}
                op["responses"].update({
                    "400": {"description": "Invalid confirmation"},
                    "409": {"description": "An exclusive migration could not start"},
                })
                op["description"] = "Create and verify replacement tags and assignments before deleting legacy tags. Results report errors per client."
            operations[method] = op
        spec["paths"][path] = operations
