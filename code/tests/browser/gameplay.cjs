// C06 通过实际按钮发起动作。只把对应业务收据的必要字段加入取证白名单。
const assert = require('node:assert/strict');
const { run, until, picture, coords, latestView, record, reportFailure } = require('./acceptance.cjs');

function pick(source, keys) {
    return Object.fromEntries(keys.filter(key => Object.hasOwn(source, key)).map(key => [key, source[key]]));
}

function readReply(row, data) {
    if (row.entities) {
        row.deaths = data.deaths || [];
        for (const [i, actor] of data.entities.entries()) {
            if (['monster', 'fish', 'npc'].includes(actor.kind)) {
                row.entities[i].name = actor.name;
            }
            if (actor.kind === 'monster') {
                Object.assign(row.entities[i], pick(actor, ['hp', 'maxHp']));
            }
        }
    }
    if (row.op === 'interact') {
        Object.assign(row, pick(data, ['requestId', 'targetId', 'pending']));
        if (data.harvest) {
            row.harvest = pick(data.harvest, ['baseId', 'itemId', 'settlementId', 'quantity', 'balanceAfter']);
        }
        if (data.dialogue) {
            row.dialogue = pick(data.dialogue, ['npcId', 'text', 'eventId']);
            if (data.dialogue.confirmation) {
                row.confirmation = pick(data.dialogue.confirmation, ['eventId', 'source', 'targetId', 'matchedSteps']);
            }
        }
    }
    if (row.op === 'inventory' && data.inventory) {
        row.owner = data.inventory.baseId;
        row.items = data.inventory.items.map(item => pick(item, ['itemId', 'quantity']));
    }
    if (row.op === 'quests' && data.quests) {
        row.quests = data.quests.map(quest => pick(quest,
            ['questId', 'stepNumber', 'totalSteps', 'source', 'targetId', 'targetName', 'count', 'required', 'completed']));
    }
    if (row.op === 'attack') {
        Object.assign(row, pick(data, ['requestId', 'targetId', 'sequence', 'hit', 'accepted', 'hp', 'maxHp', 'dead', 'reason']));
    }
}

async function approach(player, kind, targetId) {
    const target = await until(() => latestView(player).entities.find(entity =>
        entity.kind === kind && (!targetId || entity.id === targetId)), kind);
    for (let step = 0; step < 45; step++) {
        const view = latestView(player);
        const [x, y] = coords(view);
        const [tx, ty] = coords(view, target.id);
        const dx = tx - x, dy = ty - y;
        if (Math.abs(dx) + Math.abs(dy) <= 2) {
            return target.id;
        }

        let key;
        if (Math.abs(dx) > Math.abs(dy)) {
            key = dx > 0 ? 'KeyD' : 'KeyA';
        } else {
            key = dy > 0 ? 'KeyW' : 'KeyS';
        }
        const start = player.replies.length;
        await player.page.keyboard.down(key);
        try {
            await until(() => player.replies.slice(start).some(row => row.op === 'move' && row.ok), 'approach ' + kind);
        } finally {
            await player.page.keyboard.up(key);
        }
    }
    throw new Error('Could not reach ' + kind + ' using acknowledged movement.');
}

async function action(player, kind, label, op, targetId) {
    const id = await approach(player, kind, targetId);
    const actor = player.page.locator('.actor[data-entity-id="' + id + '"][data-kind="' + kind + '"]');
    const target = actor.getByRole('button');
    if (kind === 'monster') {
        // 移动怪物可能与玩家重叠。
        await target.press('Enter');
    } else {
        await target.click();
    }
    const start = player.replies.length;
    record('action', { kind, id, label });
    await player.page.getByRole('button', { name: label, exact: true }).click();
    const receipt = await until(() => player.replies.slice(start).find(row => row.op === op), op);
    assert.equal(receipt.ok, true);
    assert.equal(receipt.targetId, id);
    return receipt;
}

async function gameplay(player, world) {
    const before = await until(() => player.replies.find(row => row.op === 'inventory' && row.items), 'initial stock');
    const initialQuests = await until(() => player.replies.find(row => row.quests && row.baseId === player.roleId),
        'initial quest objectives');
    const talkStep = initialQuests.quests.find(quest => quest.source === 'Talk');
    const guide = await until(() => latestView(player).entities.find(actor =>
        actor.kind === 'npc' && actor.name === talkStep.targetName), 'named quest NPC on the map');
    const objective = player.page.locator('[data-quest-id="' + talkStep.questId + '"] p');
    await until(async () => (await objective.textContent()).includes('与 ' + guide.name + ' 交谈'), 'rendered NPC objective');
    await picture('02-world-targets', [player]);
    const gather = await action(player, 'tree', '采集', 'interact');
    assert.equal(gather.pending, false);
    assert.equal(gather.version, world.version);
    const harvest = gather.harvest;
    assert.equal(harvest.baseId, player.roleId);
    assert.ok(harvest.settlementId && harvest.quantity > 0);
    const initial = before.items.find(item => item.itemId === harvest.itemId)?.quantity || 0;
    assert.equal(initial + harvest.quantity, harvest.balanceAfter);
    await until(() => player.replies.some(row => row.owner === player.roleId &&
        row.items?.some(item => item.itemId === harvest.itemId && item.quantity === harvest.balanceAfter)), 'inventory commit');
    const balance = player.page.locator('[data-item-id="' + harvest.itemId + '"] dd');
    await until(async () => await balance.textContent() === String(harvest.balanceAfter), 'rendered balance');
    const gatherQuest = initialQuests.quests.find(q => q.source === 'Gather' && q.targetId === harvest.itemId);
    assert.ok(gatherQuest, 'configured harvest objective');
    const updated = await until(() => player.replies.flatMap(row => row.quests || []).find(q =>
        q.questId === gatherQuest.questId && (q.count > gatherQuest.count || q.completed)), 'quest advanced from awarded item');
    const questDisplay = id => player.page.locator('[data-quest-id="' + id + '"]');
    await until(async () => (await questDisplay(updated.questId).textContent()).includes(updated.count + ' / ' + updated.required),
        'rendered harvest progress');
    await picture('03-harvest-inventory', [player]);

    const talk = await action(player, 'npc', '交谈', 'interact');
    assert.equal(talk.version, world.version);
    assert.equal(talk.pending, false);
    assert.ok(talk.dialogue.eventId && talk.dialogue.text);
    assert.equal(talk.dialogue.eventId, talk.confirmation.eventId);
    assert.equal(talk.dialogue.npcId, talk.confirmation.targetId);
    const talkQuest = initialQuests.quests.find(q => q.source === 'Talk' && q.targetId === talk.dialogue.npcId);
    assert.equal(talk.confirmation.matchedSteps[talkQuest.questId], talkQuest.stepNumber);
    const nextStep = await until(() => player.replies.filter(row => row.baseId === player.roleId)
        .flatMap(row => row.quests || []).find(q => q.questId === talkQuest.questId &&
            q.stepNumber > talkQuest.stepNumber), 'quest advanced from dialogue');
    assert.equal(nextStep.completed, false);
    assert.equal(nextStep.source, 'Gather');
    assert.equal(nextStep.targetId, 'fish');
    await until(async () => (await player.page.locator('.action-result').textContent()).includes(talk.dialogue.text), 'rendered dialogue');
    await picture('04-dialogue-quest', [player]);

    const fullShoal = '银鳞鱼群 · 1/1';
    const fish = await until(() => latestView(player).entities.find(actor =>
        actor.kind === 'fish' && actor.name === fullShoal), 'visible full guide fishing spot');
    const fishing = await action(player, 'fish', '采集', 'interact', fish.id);
    assert.equal(fishing.pending, false);
    assert.equal(fishing.version, world.version);
    assert.equal(fishing.harvest.baseId, player.roleId);
    assert.equal(fishing.harvest.itemId, nextStep.targetId);
    assert.ok(fishing.harvest.settlementId && fishing.harvest.quantity > 0);
    await checkShoal(player, world, fish.id, '银鳞鱼群 · 待补充');
    await picture('04b-fish-depleted', [player]);

    const afterFishing = () => player.replies.slice(player.replies.indexOf(fishing) + 1);
    await until(() => afterFishing().some(row => row.owner === player.roleId && row.items?.some(item =>
        item.itemId === nextStep.targetId && item.quantity === fishing.harvest.balanceAfter)), 'fish in inventory');
    const complete = await until(() => afterFishing().filter(row => row.baseId === player.roleId)
        .flatMap(row => row.quests || []).find(q => q.questId === talkQuest.questId && q.completed), 'guide quest completed');
    assert.equal(complete.stepNumber, nextStep.totalSteps);
    assert.equal(complete.count, complete.required);
    const quest = questDisplay(complete.questId);
    await until(async () => await quest.getAttribute('data-completed') === 'true' &&
        (await quest.textContent()).includes('已完成'), 'rendered guide quest completion');

    await defeatMonster(player, world);
    await checkShoal(player, world, fish.id, fullShoal);
    await picture('06-guide-completed-monster-defeated', [player]);
}

async function checkShoal(player, world, fishId, expected) {
    const card = player.page.locator('.scene-card[data-scene-id="' + world.sceneId + '"][data-version="' + world.version + '"]');
    const nameplate = card.locator('.actor[data-kind="fish"][data-entity-id="' + fishId + '"] .nameplate');
    const previous = latestView(player);
    // 取此时之后收到的真实快照。若战斗期间已经补满，下一帧就能完成核对。
    const observed = await until(async () => {
        const view = latestView(player);
        if (view === previous || view.op !== 'snapshot' || view.sceneId !== world.sceneId ||
            view.version !== world.version || view.selfId !== world.selfId) {
            return false;
        }

        const actor = view.entities.find(entity => entity.id === fishId && entity.kind === 'fish');
        if (actor?.name !== expected) {
            return false;
        }

        const [rendered] = await nameplate.allTextContents();
        return rendered?.trim() === expected && { snapshotName: actor.name, renderedName: rendered.trim() };
    }, expected, 30000);
    record('fish-stock', { label: player.label, sceneId: world.sceneId, version: world.version, fishId, ...observed });
}

async function defeatMonster(player, world) {
    const monster = await until(() => latestView(player).entities.find(actor =>
        actor.kind === 'monster' && actor.name === '苔角兽' && actor.hp > 0), 'visible monster health');
    const start = player.replies.length;
    const actor = player.page.locator('.actor[data-entity-id="' + monster.id + '"]');
    let previousHp = monster.hp;
    let sequence = 0;
    let killed = false;
    for (let attempt = 0; attempt < 30; attempt++) {
        const hit = await action(player, 'monster', '攻击', 'attack', monster.id);
        assert.equal(hit.version, world.version);
        assert.ok(hit.sequence > sequence);
        sequence = hit.sequence;
        if (!hit.hit) {
            assert.ok(!hit.accepted && !hit.dead && ['cooldown', 'out_of_range'].includes(hit.reason));
            // 等实际快照更新位置，再重新核对距离、激活同一目标的攻击按钮。
            const cursor = player.replies.length;
            await until(() => player.replies.slice(cursor).some(row => row.op === 'snapshot' &&
                row.version === world.version && row.entities?.some(a => a.id === monster.id)), 'next combat snapshot');
            continue;
        }

        assert.ok(hit.accepted && hit.hp >= 0 && hit.hp < previousHp);
        assert.equal(hit.maxHp, monster.maxHp);
        const health = hit.hp + '/' + hit.maxHp;
        await until(async () => (await player.page.locator('.action-result').textContent()).includes(health),
            'rendered attack result');
        if (hit.dead) {
            assert.equal(hit.hp, 0);
            assert.equal(hit.reason, 'killed');
            killed = true;
            break;
        }

        assert.ok(hit.hp > 0);
        await until(() => latestView(player).entities.some(a => a.id === monster.id && a.hp === hit.hp),
            'authoritative monster health');
        await until(async () => (await actor.locator('.hp').textContent()).trim() === health, 'rendered monster health');
        if (previousHp === monster.hp) {
            await picture('05-monster-hit', [player]);
        }
        previousHp = hit.hp;
    }

    assert.ok(killed, 'expected a lethal hit within the bounded attack attempts');
    const replies = () => player.replies.slice(start).filter(row => row.version === world.version);
    const terminal = await until(() => replies().find(row => row.deaths?.includes(monster.id)), 'server death notification');
    // 死亡所在帧及之后的连续快照都应移除该目标，续读游标只交付一次死亡事件。
    const laterFrames = () => player.replies.slice(player.replies.indexOf(terminal))
        .filter(row => row.version === world.version && row.entities);
    await until(() => laterFrames().length >= 3, 'post-death scene snapshots');
    assert.ok(laterFrames().every(row => !row.entities.some(a => a.id === monster.id)));
    assert.equal(replies().filter(row => row.op === 'attack' && row.targetId === monster.id && row.dead).length, 1);
    assert.equal(replies().flatMap(row => row.deaths || []).filter(id => id === monster.id).length, 1);
    await actor.waitFor({ state: 'detached' });
    await player.page.locator('.death-notice').filter({ hasText: monster.name + ' 已倒下。' }).waitFor();
}

run({ name: 'C06', seconds: 300, check: gameplay, readReply }).catch(reportFailure);
