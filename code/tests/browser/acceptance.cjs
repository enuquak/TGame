// 从仓库根目录运行。依赖 Node 及 Playwright，使用本机 Chrome 的独立临时 context。
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const { randomBytes } = require('node:crypto');
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const readline = require('node:readline');
const { setTimeout: delay } = require('node:timers/promises');

const smoke = process.argv.includes('--smoke');
const root = path.resolve(__dirname, '../../..');
let output;
let events;
const started = Date.now();
const sessions = [];
let stage = 'startup';

function record(type, fields) {
    fs.appendFileSync(events, JSON.stringify({ ms: Date.now() - started, type, ...fields }) + '\n');
}

async function until(check, description, timeout = 15000) {
    const end = Date.now() + timeout;
    while (Date.now() < end) {
        const result = await check();
        if (result) {
            return result;
        }
        await delay(50);
    }
    throw new Error('timeout: ' + description);
}

function startHost(seconds) {
    const dll = path.join(root, 'build/bin/TGame.EngineTests/debug/TGame.EngineTests.dll');
    const www = path.join(root, 'build/publish/TGame.Client/debug/wwwroot');
    const child = spawn('dotnet', [dll, '--browser-host', www, String(seconds)], { cwd: root, windowsHide: true });
    let url;
    const closed = new Promise((resolve, reject) => {
        child.on('error', reject);
        child.on('exit', (code, signal) => resolve({ code, signal }));
    });
    readline.createInterface({ input: child.stdout }).on('line', line => {
        if (/^C05_SCENE (World|Dungeon) [0-9]+ [0-9]+$/.test(line)) {
            record('publication', { line });
        } else if (/^C05_URL http:\/\/127\.0\.0\.1:[0-9]+$/.test(line)) {
            url = line.slice(8);
            console.log(url);
        }
    });
    // 服务端日志可能包含业务请求。仅显示启动错误类型，不归档原始日志。
    readline.createInterface({ input: child.stderr }).on('line', line => {
        const type = line.match(/^(?:Unhandled exception\. )?([\w.]+Exception)\b/);
        if (type) {
            console.error(type[1]);
        }
    });
    return { child, closed, ready: () => Promise.race([
        until(() => url, 'fixture startup', 45000),
        closed.then(() => { throw new Error('fixture exited before readiness'); })
    ]) };
}

function capture(session) {
    const { page, label } = session;
    page.on('console', message => {
        // 仅保存客户端输出的入场、切场和首帧确认。
        const line = message.text().match(/Gate (?:主连接已登录。|已确认(?:角色入场|切场) scene=\d+ version=\d+|场景已连接 scene=\d+ version=\d+ self=\d+ x=-?\d+ y=-?\d+)/);
        if (line) {
            record('console', { label, line: line[0] });
        }
    });
    page.on('websocket', socket => {
        const channel = new URL(socket.url()).pathname;
        const pending = new Map();
        record('connect', { label, channel });
        socket.on('framesent', ({ payload }) => {
            const { id, op, data } = JSON.parse(payload.toString());
            pending.set(id, op);
            if (op === 'move') {
                session.movesSent++;
                const { dx, dy, sequence, version } = data;
                record('input', { label, dx, dy, sequence, version });
            }
        });
        socket.on('framereceived', ({ payload }) => {
            const reply = JSON.parse(payload.toString());
            const op = pending.get(reply.id);
            pending.delete(reply.id);
            const data = reply.data || {};
            const row = { label, channel, op, ok: reply.ok };
            if (!reply.ok) {
                row.error = reply.error;
            }
            // 按白名单提取服务器回执，不把原始帧、ticket、属性或口令写入磁盘。
            for (const key of ['accountId', 'id', 'baseId', 'soulId', 'sceneId', 'version', 'kind', 'selfId', 'lastSequence']) {
                if (Object.hasOwn(data, key)) {
                    row[key] = data[key];
                }
            }
            if (data.roles) {
                row.roleIds = data.roles.map(role => role.id);
            }
            if (data.entities) {
                row.entities = data.entities.map(({ id, kind, x, y }) => ({ id, kind, x, y }));
            }
            session.readReply?.(row, data);
            session.replies.push(row);
            record('reply', row);
        });
        socket.on('close', () => record('disconnect', { label, channel }));
    });
}

async function open(browser, url, label, readReply) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 800 }, locale: 'zh-CN' });
    const page = await context.newPage();
    page.setDefaultTimeout(15000);
    // 仅改变一次出站切场请求的版本或发送时间。所有应答仍通过 Kestrel 返回。
    await page.addInitScript(() => {
        const send = WebSocket.prototype.send;
        WebSocket.prototype.send = function (payload) {
            if (window.c05Travel && typeof payload === 'string') {
                const request = JSON.parse(payload);
                if (request.op === 'enterDungeon') {
                    const mode = window.c05Travel;
                    delete window.c05Travel;
                    if (mode === 'stale') {
                        request.data.version = '0';
                        return send.call(this, JSON.stringify(request));
                    }
                    if (mode === 'hold') {
                        window.c05Release = () => send.call(this, payload);
                        return;
                    }
                }
            }
            return send.call(this, payload);
        };
    });
    const session = { label, page, context, readReply, movesSent: 0, replies: [], name: 'C05' + label + randomBytes(5).toString('hex'),
        password: randomBytes(16).toString('hex'), role: '旅人' + label + randomBytes(3).toString('hex') };
    sessions.push(session);
    capture(session);
    await page.goto(url);
    await page.getByLabel('账号', { exact: true }).waitFor();
    return session;
}

function last(session, op) {
    return session.replies.findLast(row => row.op === op && row.ok);
}

async function scene(session, kind) {
    await session.page.locator('.scene-card[data-kind="' + kind + '"] .actor.self').waitFor();
    const view = await until(() => last(session, 'attach')?.kind === kind && last(session, 'attach'), 'scene attach');
    assert.equal(await session.page.locator('.scene-card').getAttribute('data-version'), view.version);
    return view;
}

async function picture(name, players) {
    for (const { page, label } of players) {
        const file = name + '-' + label + '.png';
        await page.screenshot({ path: path.join(output, file), fullPage: true, mask: [page.locator('input')] });
        record('image', { label, file });
    }
}

async function login(session, create) {
    const { page, name, password, role } = session;
    const account = page.getByLabel('账号', { exact: true });
    const secret = page.getByLabel('密码', { exact: true });
    if (create) {
        await page.getByRole('button', { name: '注册', exact: true }).click();
        await account.fill(name);
        await secret.fill(password);
        await page.locator('form button.primary').click();
        await page.getByText(/已注册账号/).waitFor();
        assert.ok(last(session, 'register').accountId);
    }
    await account.fill(name);
    await secret.fill(password);
    await page.locator('form button.primary').click();
    await page.getByRole('heading', { name: '选择角色' }).waitFor();
    if (create) {
        await page.getByLabel('新角色名').fill(role);
        await page.getByRole('button', { name: '创建角色' }).click();
    }
    const choice = page.locator('button.role').filter({ hasText: role });
    await choice.waitFor();
    const id = await choice.getAttribute('data-role-id');
    if (create) {
        session.roleId = id;
        assert.equal(last(session, 'createRole').id, id);
    } else {
        assert.equal(id, session.roleId);
        assert.ok(last(session, 'login').roleIds.includes(id));
    }
    await picture(create ? '01-role' : '09-restored-role', [session]);
    await choice.click();
    const view = await scene(session, 'World');
    const admission = last(session, 'selectRole');
    assert.equal(admission.baseId, id);
    assert.equal(admission.soulId, view.selfId);
    assert.equal(admission.version, view.version);
    return view;
}

function latestView(session) {
    return session.replies.findLast(row => row.entities);
}

function coords(view, id = view.selfId) {
    const actor = view.entities.find(entity => entity.id === id);
    return actor && [actor.x, actor.y];
}

async function move(session, key, expectedAxis, sign) {
    const { page, label } = session;
    await page.bringToFront();
    const initial = latestView(session);
    const origin = coords(initial);
    const index = session.replies.length;
    record('keydown', { label, key });
    await page.keyboard.down(key);
    try {
        await until(() => {
            const moves = session.replies.slice(index).filter(row => row.op === 'move' && row.ok);
            return moves.length >= 2 && sign * (coords(moves.at(-1))[expectedAxis] - origin[expectedAxis]) >= 2;
        }, label + ' ' + key + ' continuous movement');
    } finally {
        await page.keyboard.up(key);
        record('keyup', { label, key });
    }
    const stopped = await stationary(session);
    assert.equal(stopped[1 - expectedAxis], origin[1 - expectedAxis]);
    return stopped;
}

async function stationary(session) {
    const index = session.replies.length;
    const idle = await until(() => {
        const rows = session.replies.slice(index).filter(row => row.op === 'snapshot' && row.ok);
        return rows.length >= 3 && rows;
    }, session.label + ' stationary snapshots');
    const first = coords(idle[0]);
    for (const row of idle) {
        assert.deepEqual(coords(row), first);
    }
    return first;
}

async function together(a, b) {
    await until(() => {
        const av = latestView(a), bv = latestView(b);
        return av.sceneId === bv.sceneId &&
            JSON.stringify(coords(av, bv.selfId)) === JSON.stringify(coords(bv)) &&
            JSON.stringify(coords(bv, av.selfId)) === JSON.stringify(coords(av));
    }, 'reciprocal AOI positions');
    for (const [observer, other] of [[a, b], [b, a]]) {
        await observer.page.locator('.actor[data-entity-id="' + latestView(other).selfId + '"]').waitFor();
    }
}

async function roundtrip(browser, url, a, a1) {
    const b = await open(browser, url, 'B');
    const b1 = await login(b, true);
    assert.notEqual(a1.selfId, b1.selfId);
    assert.notEqual(a.roleId, b.roleId);
    await together(a, b);
    await picture('03-world-together', [a, b]);

    stage = 'world controls';
    await move(a, 'KeyA', 0, -1);
    await move(a, 'KeyS', 1, -1);
    await move(a, 'KeyD', 0, 1);
    await together(a, b);
    await picture('04-world-movement', [a, b]);

    // 无头 Chrome 的顶层标签页可同时报告焦点。将焦点交给子浏览上下文，
    // 由浏览器向游戏窗口发送可信 blur；物理键在检验停止位置后才抬起。
    await a.page.bringToFront();
    const mark = a.replies.length;
    await a.page.keyboard.down('KeyW');
    try {
        await until(() => a.replies.slice(mark).some(row => row.op === 'move'), 'held key');
        await a.page.evaluate(() => {
            const frame = document.createElement('iframe');
            frame.id = 'c05-focus';
            frame.srcdoc = '<button>切换焦点</button>';
            frame.style.cssText = 'position:fixed;top:0;left:0;z-index:1000;width:120px;height:45px';
            window.addEventListener('blur', e => { window.c05Blur = e.isTrusted; }, { once: true });
            document.body.append(frame);
        });
        await a.page.frameLocator('#c05-focus').getByRole('button').click();
        await a.page.waitForFunction(() => window.c05Blur === true);
        record('blur', { label: 'A' });
        await stationary(a);
    } finally {
        await a.page.keyboard.up('KeyW');
        await a.page.evaluate(() => document.querySelector('#c05-focus')?.remove());
    }

    stage = 'rejected travel';
    await a.page.bringToFront();
    await a.page.evaluate(() => { window.c05Travel = 'stale'; });
    await a.page.locator('button.travel').click();
    await until(() => a.replies.some(r => r.op === 'enterDungeon' && r.error === 'FailedPrecondition'), stage);
    await a.page.locator('.scene-card[data-version="' + a1.version + '"] .actor.self').waitFor();
    await move(a, 'KeyD', 0, 1);
    await picture('05-rejected-still-world', [a]);

    stage = 'travel with input during loading';
    await a.page.evaluate(() => { window.c05Travel = 'hold'; });
    await a.page.locator('button.travel').click();
    await a.page.waitForFunction(() => typeof window.c05Release === 'function');
    const movesBeforeLoading = a.movesSent;
    record('loading-keydown', { label: 'A', key: 'KeyD' });
    await a.page.keyboard.down('KeyD');
    await delay(350);
    await a.page.keyboard.up('KeyD');
    record('loading-keyup', { label: 'A', key: 'KeyD' });
    assert.equal(a.movesSent, movesBeforeLoading);
    await picture('06-loading', [a]);
    await a.page.evaluate(() => { window.c05Release(); delete window.c05Release; });
    const dungeon = await scene(a, 'Dungeon');
    assert.notEqual(a1.sceneId, dungeon.sceneId);
    assert.notEqual(a1.version, dungeon.version);
    assert.equal(a1.selfId, dungeon.selfId);
    assert.equal(last(a, 'enterDungeon').baseId, a.roleId);
    await stationary(a);
    await move(a, 'KeyW', 1, 1);
    await move(b, 'KeyD', 0, 1);
    assert.equal(latestView(b).version, b1.version);
    assert.ok(!coords(latestView(a), b1.selfId) && !coords(latestView(b), a1.selfId));
    await picture('07-dungeon-isolation', [a, b]);

    stage = 'return and refresh';
    await a.page.locator('button.travel').click();
    const returned = await scene(a, 'World');
    assert.equal(last(a, 'exitDungeon').baseId, a.roleId);
    assert.equal(returned.sceneId, a1.sceneId);
    assert.equal(returned.selfId, a1.selfId);
    assert.equal(new Set([a1.version, dungeon.version, returned.version]).size, 3);
    await together(a, b);
    await picture('08-world-reunited', [a, b]);
    await a.page.reload();
    const restored = await login(a, false);
    assert.equal(restored.selfId, a1.selfId);
    assert.equal(restored.sceneId, a1.sceneId);
    assert.notEqual(restored.version, returned.version);
    await together(a, b);
    await picture('10-restored-world', [a, b]);
}

async function run({ name = 'C05', seconds = 600, check, readReply } = {}) {
    output = fs.mkdtempSync(path.join(process.env.C05_OUTPUT || os.tmpdir(), 'TGame-' + name + '-'));
    events = path.join(output, 'events.jsonl');
    console.log(name + ' evidence ' + output);
    const host = startHost(seconds);
    let browser;
    let passed = false;
    try {
        const url = await host.ready();
        browser = await chromium.launch({ channel: process.env.C05_BROWSER || 'chrome', headless: true });
        stage = 'register/login/main scene';
        const a = await open(browser, url, 'A', readReply);
        const world = await login(a, true);
        if (check) {
            stage = 'gameplay';
            await check(a, world);
        } else {
            stage = 'world WASD';
            await move(a, 'KeyW', 1, 1);
            await picture('02-world-walk', [a]);
            if (!smoke) {
                await roundtrip(browser, url, a, world);
            }
        }
        passed = true;
    } finally {
        if (!passed && browser) {
            await picture('failed', sessions).catch(() => {});
        }
        try {
            await browser?.close();
            if (host.child.exitCode === null && host.child.stdin.writable) {
                host.child.stdin.end('stop\n');
            }
            const result = await until(async () => Promise.race([host.closed, delay(100, null)]), 'fixture shutdown', 20000);
            assert.equal(result.code, 0, 'fixture shutdown');
        } catch (error) {
            passed = false;
            host.child.kill();
            throw error;
        } finally {
            fs.writeFileSync(path.join(output, 'result.json'), JSON.stringify({
                name, mode: smoke ? 'smoke' : 'acceptance', passed, stage, durationMs: Date.now() - started
            }, null, 2));
        }
    }
    console.log('PASS ' + (smoke ? 'smoke' : name) + ' ' + output);
}

function reportFailure(error) {
    // Playwright 的原始调用日志可能包含 input.fill 的值。
    console.error('Failed in ' + stage + ' (' + error.name + '). Evidence: ' + output);
    process.exitCode = 1;
}

module.exports = { run, until, picture, coords, latestView, record, reportFailure };
if (require.main === module) {
    run().catch(reportFailure);
}
