"use strict";

// 仅供直接启动独占浏览器的测试执行器选用。不会接管现有 PID，也不替换驱动自己的退出流程。
const { spawn } = require("node:child_process");
const { randomBytes, createHash } = require("node:crypto");
const { mkdirSync } = require("node:fs");
const { tmpdir } = require("node:os");
const { join } = require("node:path");
const { createConnection } = require("node:net");

function launchTestBrowser(executable, args = [], options = {}) {
  if (options.shell || options.detached || options.windowsVerbatimArguments ||
      args.some(arg => /^[-/]+(user-data-dir|profile-directory|type|restore-last-session)(=|$)/i.test(arg) || arg === "--"))
    throw new Error("专用测试浏览器必须由当前进程直接启动并使用新的独立目录");
  const proof = randomBytes(32);
  const profile = join(tmpdir(), "ZhulongTest-" + createHash("sha256").update(proof).digest("hex"));
  mkdirSync(profile);
  const child = spawn(executable, ["--enable-automation", "--user-data-dir=" + profile, ...args], options);
  const pid = child.pid;
  let handedBack = false;
  // 两次同步核对同一任务。测试方须明确确认已结束、无其他使用者、证据已保存、常规退出失败。
  function finish(check) {
    const confirmed = () => {
      try {
        const state = check();
        return state?.finished === true && state?.exclusive === true &&
          state?.saved === true && state?.normalExitFailed === true;
      } catch { return false; }
    };
    if (!pid || child.exitCode !== null || child.signalCode !== null) return Promise.resolve("gone");
    if (handedBack || !confirmed()) return Promise.resolve("retained");
    handedBack = true;
    return new Promise(resolve => {
      const pipe = createConnection("\\\\.\\pipe\\Zhulong.CompletedTest.v1");
      const done = status => { pipe.destroy(); resolve(status); };
      const request = Buffer.alloc(40);
      request.write("ZTC1");
      request.writeInt32LE(pid, 4);
      proof.copy(request, 8);
      pipe.setTimeout(14000, () => done("unknown"));
      pipe.on("error", () => done("unknown"));
      pipe.on("close", () => resolve("unknown"));
      pipe.on("connect", () => pipe.write(request));
      let pending = Buffer.alloc(0);
      pipe.on("data", data => {
        pending = Buffer.concat([pending, data]);
        if (pending.length === 1 && pending[0] < 5) {
          resolve(["retained", "unknown", "gone", "closed", "review"][pending[0]]);
          return pipe.end(Buffer.from([1]));
        }
        if (pending.length < 16) return;
        if (pending.length !== 16 || pending[0] !== 255 || !confirmed()) return done("retained");
        pipe.write(pending);
        pending = Buffer.alloc(0);
      });
    });
  }
  return { child, profile, finish };
}

module.exports = { launchTestBrowser };
