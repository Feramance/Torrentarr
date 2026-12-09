"""WebUI and API operations for tag migration and queued configuration renames."""

PREFIXES = ("/web", "/api")
JOB_PATHS = ("/torrent-tag-migration/{id}", "/config/rename-jobs/{id}", "/config/rename-jobs/latest")
EXTENSION_PATHS = {prefix + path for prefix in PREFIXES for path in ("/torrent-tag-migration", *JOB_PATHS)}


def apply(spec):
    def array(items):
        return {"type": "array", "items": items}

    def ref(name):
        return {"$ref": f"#/components/schemas/{name}"}

    def obj(**properties):
        return {"type": "object", "properties": properties, "required": list(properties)}

    def json_content(schema):
        return {"application/json": {"schema": schema}}

    def response(description, schema):
        return {"description": description, "content": json_content(schema)}

    def operation(prefix, summary, **responses):
        result = {
            "summary": summary,
            "tags": ["WebUI"],
            "responses": {**responses, "401": {"$ref": "#/components/responses/Unauthorized"}},
        }
        if prefix == "/api":
            result["security"] = [{"bearerAuth": []}]
        return result

    def job(result):
        return obj(id={"type": "string", "format": "uuid"},
                   state={"type": "string", "enum": ["queued", "running", "completed", "failed"]},
                   result=result, error={"type": "string", "nullable": True})

    string = {"type": "string"}
    count = {"type": "integer", "minimum": 0}
    clients = array(ref("TagMigrationClient"))
    spec["components"]["schemas"].update({
        "TagMigrationClient": obj(clientId=string, legacyTags=array(string)),
        "TagMigrationStatus": obj(clients=clients, unavailableClients=array(string),
                                  job={"allOf": [ref("TagMigrationJob")], "nullable": True}),
        "TagMigrationRequest": obj(clients=clients),
        "TagMigrationResult": obj(clientId=string, tagsMigrated=count, torrentsUpdated=count,
                                  error={"type": "string", "nullable": True}),
        "TagMigrationJob": job({**array(ref("TagMigrationResult")), "nullable": True}),
        "ConfigurationRenameJob": job({"allOf": [ref("ConfigUpdateResponse")], "nullable": True}),
    })
    for prefix in PREFIXES:
        post = operation(prefix, "Queue confirmed qBitrr tag migration", **{
            "202": response("Migration queued", ref("TagMigrationJob")),
            "400": {"description": "Invalid confirmation"},
            "409": {"description": "A different migration is active"},
        })
        post["requestBody"] = {"required": True, "content": json_content(ref("TagMigrationRequest"))}
        post["description"] = "Create and verify replacement tags and assignments before deleting legacy tags. Poll the returned job for results."
        spec["paths"][prefix + "/torrent-tag-migration"] = {
            "get": operation(prefix, "Detect qBitrr tags on torrent clients",
                             **{"200": response("OK", ref("TagMigrationStatus"))}),
            "post": post,
        }
        for path, model in zip(JOB_PATHS, ("TagMigrationJob", "ConfigurationRenameJob", "ConfigurationRenameJob")):
            schema = ref(model)
            if path.endswith("/latest"):
                schema = {"allOf": [schema], "nullable": True}
            lookup = operation(prefix, "Get background operation status", **{"200": response("OK", schema)})
            if path.endswith("/{id}"):
                lookup["parameters"] = [{"name": "id", "in": "path", "required": True,
                                         "schema": {"type": "string", "format": "uuid"}}]
                lookup["responses"]["404"] = {"description": "Job unavailable or expired"}
            spec["paths"][prefix + path] = {"get": lookup}
        spec["paths"][prefix + "/config"]["post"]["responses"]["202"] = response(
            "Instance rename queued", ref("ConfigurationRenameJob"))
