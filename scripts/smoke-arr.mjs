import http from "node:http";
import fs from "node:fs";

// Isolated Arr responses for the published Host/worker smoke tests.
const pending = process.argv[3];
let heldCatalogRead = false;
const server = http.createServer((request, response) => {
  response.setHeader("Content-Type", "application/json");
  if (pending && request.method !== "GET" && request.method !== "HEAD") {
    fs.writeFileSync(pending + ".write", request.method);
    response.writeHead(405).end();
    return;
  }
  if (pending && !heldCatalogRead && request.method === "GET" && request.url?.split("?")[0] === "/api/v3/movie") {
    // Only the original worker's first catalog read hangs. Its replacement sees a normal empty catalog.
    heldCatalogRead = true;
    response.once("close", () => {
      if (!response.writableEnded) fs.writeFileSync(pending + ".closed", "closed");
    });
    fs.writeFileSync(pending, "pending");
    return;
  }
  const body = request.url?.includes("/queue") ? { records: [], totalRecords: 0 }
    : request.url?.includes("/system/status") ? { version: "5.0.0" }
    : request.method === "POST" ? { id: 1, status: "completed" } : [];
  response.end(JSON.stringify(body));
});
server.listen(0, "127.0.0.1", () => {
  const portFile = process.argv[2];
  // The runner uses file existence as readiness; publish the complete port atomically.
  fs.writeFileSync(portFile + ".tmp", String(server.address().port), { flag: "wx" });
  fs.renameSync(portFile + ".tmp", portFile);
});
