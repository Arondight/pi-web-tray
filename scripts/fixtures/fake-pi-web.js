"use strict";

const crypto = require("crypto");
const fs = require("fs");
const http = require("http");
const path = require("path");

const fixtureRoot = path.resolve(__dirname, "..", "..", "..", "..", "..");
const config = JSON.parse(fs.readFileSync(path.join(fixtureRoot, "fixture.json"), "utf8"));
const packageJson = JSON.parse(fs.readFileSync(path.join(__dirname, "..", "package.json"), "utf8"));
const args = process.argv.slice(2);

function record(action, extra) {
  const entry = Object.assign({ action, args, pid: process.pid }, extra || {});
  fs.appendFileSync(config.piWebLog, JSON.stringify(entry) + "\n");
}

function portFrom(argsToParse) {
  let index = argsToParse.indexOf("--port");
  if (index < 0) index = argsToParse.indexOf("-p");
  if (index < 0 || index + 1 >= argsToParse.length) return 0;
  const value = Number(argsToParse[index + 1]);
  return Number.isInteger(value) && value > 0 && value <= 65535 ? value : 0;
}

function statePath(port) {
  return path.join(config.stateDir, "fake-pi-web-state-" + port + ".json");
}

function writeEventFile(destination, value) {
  fs.mkdirSync(config.stagingDir, { recursive: true });
  fs.mkdirSync(path.dirname(destination), { recursive: true });
  const temporary = path.join(config.stagingDir, path.basename(destination) + ".tmp");
  fs.writeFileSync(temporary, JSON.stringify(value));
  fs.renameSync(temporary, destination);
}

function request(port, method, requestPath, token) {
  return new Promise((resolve, reject) => {
    const req = http.request({
      host: "127.0.0.1",
      port,
      path: requestPath,
      method,
      agent: false,
      headers: {
        Connection: "close",
        "x-pi-web-fixture-token": token || ""
      }
    }, (res) => {
      let body = "";
      res.setEncoding("utf8");
      res.on("data", (chunk) => { body += chunk; });
      res.on("end", () => {
        if (res.statusCode < 200 || res.statusCode >= 300) {
          reject(new Error("Fixture HTTP status " + res.statusCode + ": " + body));
          return;
        }
        resolve(body);
      });
    });
    req.setTimeout(5000, () => req.destroy(new Error("Fixture HTTP request timed out.")));
    req.on("error", reject);
    req.end();
  });
}

async function main() {
  record("probe");

  if (args.length === 1 && ["--version", "-v", "version"].includes(args[0])) {
    process.stdout.write(packageJson.version + "\n");
    return;
  }
  if (args.length === 0 || ["--help", "-h", "help"].includes(args[0])) {
    if (args.length === 1) {
      process.stdout.write("fake pi-web fixture: start with -p PORT; status --port PORT; stop --port PORT\n");
      return;
    }
  }
  if (args[0] === "status") {
    const port = portFrom(args);
    if (!port) throw new Error("status requires --port PORT");
    process.stdout.write(await request(port, "GET", "/__fixture_status", "") + "\n");
    return;
  }
  if (args[0] === "stop") {
    const port = portFrom(args);
    if (!port) throw new Error("stop requires --port PORT");
    const state = JSON.parse(fs.readFileSync(statePath(port), "utf8"));
    process.stdout.write(await request(port, "POST", "/__fixture_stop", state.token) + "\n");
    return;
  }

  const port = portFrom(args);
  if (!port) throw new Error("start requires -p PORT or --port PORT");
  const instanceId = crypto.randomBytes(16).toString("hex");
  const identity = {
    instanceId,
    pid: process.pid,
    port,
    scriptPath: path.resolve(process.argv[1]),
    nodePath: process.execPath,
    startedAt: new Date().toISOString(),
    token: crypto.randomBytes(32).toString("hex")
  };
  identity.readyFile = path.join(config.stateDir, "listener-" + instanceId + ".ready");
  identity.stoppedFile = path.join(config.stateDir, "listener-" + instanceId + ".stopped");

  const server = http.createServer((req, res) => {
    const requestPath = req.url.split("?", 1)[0];
    if (req.method === "GET" && requestPath === "/") {
      res.writeHead(200, { "Content-Type": "text/plain", Connection: "close" });
      res.end("pi-web fixture " + instanceId + "\n");
      return;
    }
    if (req.method === "GET" && requestPath === "/__fixture_status") {
      res.writeHead(200, { "Content-Type": "application/json", Connection: "close" });
      res.end(JSON.stringify(Object.assign({ marker: "pi-web" }, identity)));
      return;
    }
    if (req.method === "POST" && requestPath === "/__fixture_stop") {
      if (req.headers["x-pi-web-fixture-token"] !== identity.token) {
        res.writeHead(403, { "Content-Type": "text/plain", Connection: "close" });
        res.end("invalid fixture token\n");
        return;
      }
      res.writeHead(200, { "Content-Type": "application/json", Connection: "close" });
      res.on("finish", () => {
        server.close(() => {
          writeEventFile(identity.stoppedFile, identity);
          record("stopped", { instanceId });
          process.exit(0);
        });
        server.closeIdleConnections();
      });
      res.end(JSON.stringify({ marker: "pi-web", stopping: instanceId }));
      return;
    }
    res.writeHead(404, { "Content-Type": "text/plain", Connection: "close" });
    res.end("not found\n");
  });
  server.on("error", (error) => {
    record("error", { message: error.message, instanceId });
  });
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(port, "127.0.0.1", resolve);
  });
  fs.mkdirSync(config.stateDir, { recursive: true });
  fs.writeFileSync(statePath(port), JSON.stringify(identity));
  writeEventFile(identity.readyFile, identity);
  record("listening", { instanceId, port });
}

main().catch((error) => {
  record("error", { message: error.message });
  process.stderr.write(error.stack + "\n");
  process.exitCode = 1;
});
