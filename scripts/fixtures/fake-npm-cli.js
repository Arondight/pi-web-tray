"use strict";

const fs = require("fs");
const path = require("path");

const fixtureRoot = path.resolve(__dirname, "..", "..", "..", "..");
const config = JSON.parse(fs.readFileSync(path.join(fixtureRoot, "fixture.json"), "utf8"));
const args = process.argv.slice(2);
fs.appendFileSync(config.npmLog, JSON.stringify({ args, pid: process.pid }) + "\n");

function isExact(expected) {
  return args.length === expected.length && args.every((value, index) => value === expected[index]);
}

if (isExact(["--version"])) {
  process.stdout.write("11.6.2\n");
} else if (isExact(["prefix", "-g"])) {
  process.stdout.write(config.prefix + "\n");
} else if (isExact(["config", "get", "registry"])) {
  process.stdout.write(config.registry + "\n");
} else {
  process.stderr.write("The offline fixture blocked npm command: " + args.join(" ") + "\n");
  process.exitCode = 97;
}
