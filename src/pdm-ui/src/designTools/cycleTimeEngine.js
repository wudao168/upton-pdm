// Integer microseconds keep simultaneous events aligned after decimal additions.
const ticks = 1e6;
export const maxCycleTimeJobs = 150000
export const maxCycleTimeStations = 32
export const defaultCycleTimeFeedQuantity = 1
const formattedJobLimit = maxCycleTimeJobs.toLocaleString('en-US')
const conflictLimit = 3000;
const maxObservedPeriod = 64;
const clean = value => String(value ?? '').trim();
const finiteInput = value => value !== null && value !== undefined && clean(value) !== '' && Number.isFinite(Number(value));
const decimalInput = /^[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?$/i;
const arrivalTicks = (index, feed, feedQuantity) => Math.floor(index / feedQuantity) * feed;

export function cycleTimeArrivalTime(piece, feed, feedQuantity = defaultCycleTimeFeedQuantity) {
  return arrivalTicks(piece - 1, Math.round(Number(feed) * ticks), Number(feedQuantity)) / ticks;
}

function compile(config) {
  const errors = [];
  const issue = (stepId, message, en) => errors.push({stepId, message, en});
  const rows = Array.isArray(config?.steps) ? config.steps : [];
  const quantity = Number(config?.quantity);
  const feed = Math.round(Number(config?.feed) * ticks);
  const rawFeedQuantity = config?.feedQuantity;
  const feedQuantity = rawFeedQuantity === undefined ? defaultCycleTimeFeedQuantity
    : typeof rawFeedQuantity === 'number' || (typeof rawFeedQuantity === 'string' && decimalInput.test(rawFeedQuantity.trim()))
      ? Number(rawFeedQuantity) : NaN;
  const stationCount = Number(config?.stations ?? 1);
  const sharedResources = new Set(Array.isArray(config?.sharedResources) ? config.sharedResources.map(clean) : []);
  if (!Number.isSafeInteger(quantity) || quantity < 1)
    issue(null, '生产数量须为正整数', 'Quantity must be a positive integer.');
  if (!finiteInput(config?.feed) || Number(config.feed) < 0 || !Number.isSafeInteger(feed))
    issue(null, '供料间隔须为有效的非负秒数', 'Feed interval must be a valid nonnegative duration.');
  if (!Number.isSafeInteger(feedQuantity) || feedQuantity < 1 || feedQuantity > maxCycleTimeJobs)
    issue(null, `投料数量须为 1–${maxCycleTimeJobs} 的整数`, `Feed quantity must be a whole number from 1 to ${formattedJobLimit}.`);
  if (!rows.length) issue(null, '请至少添加一个步骤', 'Add at least one step.');
  if (quantity * rows.length > maxCycleTimeJobs)
    issue(null, `本次模拟最多支持 ${maxCycleTimeJobs} 个动作实例，请减少数量或步骤`, `The simulation supports up to ${formattedJobLimit} step instances.`);
  if (!Number.isSafeInteger(stationCount) || stationCount < 1 || stationCount > maxCycleTimeStations)
    issue(null, `工位数须为 1–${maxCycleTimeStations} 的整数`, `Station count must be a whole number from 1 to ${maxCycleTimeStations}.`);

  const ids = new Map(), groupKeys = new Map(), resourceKeys = new Map(), resourceNames = [];
  const sharedClaims = new Set();
  const groups = [], steps = [];
  for (const [i, source] of rows.entries()) {
    const row = source || {};
    const id = clean(row.id), name = clean(row.name), duration = Math.round(Number(row.duration) * ticks);
    if (!id || ids.has(id)) issue(row.id, '步骤编号须唯一且非空', 'Step IDs must be unique and nonempty.');
    if (!name) issue(row.id, '请输入步骤名称', 'Enter a step name.');
    if (!finiteInput(row.duration) || Number(row.duration) < 0 || !Number.isSafeInteger(duration))
      issue(row.id, '耗时须为有效的非负秒数', 'Duration must be a valid nonnegative number.');
    ids.set(id, i);
    const sync = clean(row.sync), groupKey = sync ? 'sync:' + sync : 'step:' + i;
    if (!groupKeys.has(groupKey)) {
      groupKeys.set(groupKey, groups.length);
      groups.push({members: [], resources: [], claimants: new Map(), collisions: new Map(), sync, predecessors: new Set(), incomingTransfers: []});
    }
    const g = groupKeys.get(groupKey);
    if (row.resources != null && (!Array.isArray(row.resources) || row.resources.some(r => typeof r !== 'string')))
      issue(row.id, '模块须为名称列表', 'Modules must be a list of names.');
    const labels = Array.isArray(row.resources) ? [...new Set(row.resources.map(clean).filter(Boolean))] : [clean(row.resource)];
    if (!labels.length) labels.push('');
    const claims = [];
    for (const label of labels) {
      const key = label ? 'resource:' + label : 'step:' + i;
      if (!resourceKeys.has(key)) {
        resourceKeys.set(key, resourceNames.length);
        resourceNames.push(label || name + ' [' + id + ']');
      }
      const r = resourceKeys.get(key);
      if (label && sharedResources.has(label)) sharedClaims.add(r);
      if (groups[g].claimants.has(r)) {
        if (!groups[g].collisions.has(r)) groups[g].collisions.set(r, [groups[g].claimants.get(r)]);
        groups[g].collisions.get(r).push(i);
      } else {
        groups[g].claimants.set(r, i);
        groups[g].resources.push(r);
      }
      claims.push(r);
    }
    groups[g].members.push(i);
    steps.push({id: row.id, name, duration, claims, g, successors: [],
      downstream: [], handoff: clean(row.handoff) || 'none', target: -1, buffer: clean(row.buffer)});
  }
  for (const group of groups) {
    for (const [r, members] of group.collisions) {
      const relatedStepIds = members.map(i => steps[i].id);
      const labels = members.map(i => steps[i].name + ' [' + steps[i].id + ']').join(', ');
      const resource = resourceNames[r];
      errors.push({code: 'sync-resource', stepId: relatedStepIds[0], relatedStepIds,
        message: '同步组「' + group.sync + '」内，' + labels + ' 同时需要独占模块「' + resource + '」',
        en: 'Simultaneous group "' + group.sync + '": ' + labels + ' require exclusive module "' + resource + '".'});
    }
  }
  for (const [i, row] of rows.entries()) {
    if (!Array.isArray(row?.preds) && row?.preds != null) {
      issue(row.id, '前序步骤格式错误', 'Predecessors must be a list.');
      continue;
    }
    for (const id of new Set((row?.preds || []).map(clean))) {
      if (!ids.has(id)) {
        issue(row?.id, '所选前序步骤不存在', 'A selected predecessor does not exist.');
        continue;
      }
      const p = ids.get(id), g = steps[i].g;
      if (steps[p].g === g) {
        issue(row.id, '步骤不能依赖自身或同一同步组内的步骤', 'A step cannot depend on itself or on a member of its simultaneous group.');
        continue;
      }
      groups[g].predecessors.add(p);
      steps[p].successors.push(i);
    }
  }
  for (const [i, s] of steps.entries()) {
    if (s.handoff === 'none') continue;
    if (!['buffer', 'direct'].includes(s.handoff)) {
      issue(s.id, '请选择有效的交接方式', 'Choose a valid handoff type.');
      continue;
    }
    const targetId = clean(rows[i]?.target);
    const target = targetId ? ids.get(targetId) : (s.successors.length === 1 ? s.successors[0] : -1);
    if (!s.successors.includes(target)) {
      issue(s.id, '请指定一个直接后续步骤作为交接对象', 'Choose an immediate successor for this handoff.');
      continue;
    }
    s.target = steps[target].g;
    groups[s.target].incomingTransfers.push(i);
  }
  for (const [g, group] of groups.entries())
    for (const p of group.predecessors) steps[p].downstream.push(g);
  // Topological traversal checks the graph after merging simultaneous starts.
  const incoming = groups.map(g => g.predecessors.size);
  const roots = groups.map((_, i) => i).filter(i => !incoming[i]);
  const order = roots.slice();
  for (let head = 0; head < order.length; head++)
    for (const i of groups[order[head]].members)
      for (const g of steps[i].downstream)
        if (--incoming[g] === 0) order.push(g);
  if (order.length !== groups.length) {
    const g = incoming.findIndex(n => n > 0);
    issue(steps[groups[g].members[0]].id, '前序或同步设置形成循环，请检查工序关系', 'Predecessor or simultaneous relationships contain a cycle.');
  }
  const totalTicks = steps.reduce((sum, step) => sum + step.duration, 0);
  if (Number.isSafeInteger(quantity) && quantity >= 1 && Number.isSafeInteger(feedQuantity) && feedQuantity >= 1 &&
    !Number.isSafeInteger(totalTicks * quantity + arrivalTicks(quantity - 1, feed, feedQuantity)))
    issue(null, '总时长超出可精确计算的范围', 'Total duration exceeds the precision range.');
  return {errors, steps, groups, roots, quantity, feed, feedQuantity, resourceNames, stationCount, sharedClaims};
}

class Queue {
  constructor(compare) { this.items = []; this.compare = compare; }
  get first() { return this.items[0]; }
  push(value) {
    const a = this.items;
    let i = a.length;
    a.push(value);
    while (i) {
      const p = (i - 1) >> 1;
      if (this.compare(a[p], value) <= 0) break;
      a[i] = a[p]; i = p;
    }
    a[i] = value;
  }
  pop() {
    const a = this.items, result = a[0], value = a.pop();
    if (!a.length) return result;
    let i = 0;
    while (2*i + 1 < a.length) {
      let c = 2*i + 1;
      if (c + 1 < a.length && this.compare(a[c+1], a[c]) < 0) c++;
      if (this.compare(a[c], value) >= 0) break;
      a[i] = a[c]; i = c;
    }
    a[i] = value;
    return result;
  }
}

function simulate(model, quantity, collect) {
  const {steps, groups, roots, feed, feedQuantity, stationCount, sharedClaims} = model;
  const parallel = stationCount > 1;
  const stationLabels = Array.from({length: stationCount}, (_, i) => '工位 ' + (i + 1) + ' / Station ' + (i + 1));
  const resourceNames = [], sharedIds = new Map();
  const stationResources = Array.from({length: stationCount}, (_, station) =>
    model.resourceNames.map((name, claim) => {
      const shared = sharedClaims.has(claim);
      if (sharedIds.has(claim)) return sharedIds.get(claim);
      const qualifier = shared ? '公用 / Shared' : stationLabels[station];
      const index = resourceNames.push(parallel ? qualifier + ' · ' + name : name) - 1;
      if (shared) sharedIds.set(claim, index);
      return index;
    })
  );
  const priority = (a, b) => a.job.piece - b.job.piece || a.g - b.g;
  const ready = new Queue(priority);
  const ends = new Queue((a, b) => a.time - b.time || a.job.piece - b.job.piece || a.i - b.i);
  const resources = Array.from({length: resourceNames.length}, () => ({
    owner: null, heldFor: -1, waking: false, wait: new Queue(priority), history: collect ? [] : null
  }));
  const events = [], outputs = [], conflicts = [];
  let conflictsTruncated = false;
  const freeStations = Array.from({length: stationCount}, (_, station) => station);
  let arrived = 0, assigned = 0, now = 0, nextArrival = 0;

  const event = (job, s, start, end, kind, resource) => {
    if (!collect) return;
    const entry = {piece: job.piece, stepId: s.id, resource, name: s.name, start: start / ticks, end: end / ticks, kind};
    if (parallel) entry.station = job.station + 1;
    events.push(entry);
  };
  function dispatch() {
    while (assigned < arrived && (!parallel || freeStations.length)) {
      const station = parallel ? freeStations.shift() : 0;
      const job = {piece: ++assigned, station, unfinished: steps.length, transfers: new Map(), remaining: groups.map(g => g.predecessors.size)};
      for (const g of roots) ready.push({job, g, wokenBy: -1, readyAt: now});
    }
  }
  function wake(r) {
    const resource = resources[r];
    if (resource.owner || resource.waking || !resource.wait.first) return;
    const next = resource.wait.pop();
    next.wokenBy = r;
    resource.waking = true;
    ready.push(next);
  }
  function release(r) {
    const resource = resources[r];
    if (collect && resource.since < now)
      resource.history.push({start: resource.since, end: now, piece: resource.owner.piece, i: resource.step});
    resource.owner = null;
    resource.heldFor = -1;
    wake(r);
  }
  // Exclusive occupation histories are ordered and disjoint. Intersect them
  // with each actual ready-to-start wait; do not enumerate queued contenders
  // on every clock tick or count time spent waiting for a predecessor.
  function recordConflicts(job, g, readyAt) {
    if (!collect || conflictsTruncated || readyAt === now) return;
    const group = groups[g];
    for (const claim of group.resources) {
      const r = stationResources[job.station][claim];
      const history = resources[r].history;
      let lo = 0, hi = history.length;
      while (lo < hi) {
        const mid = lo + ((hi - lo) >> 1);
        if (history[mid].end <= readyAt) lo = mid + 1;
        else hi = mid;
      }
      const step = steps[group.claimants.get(claim)];
      for (let k = lo; k < history.length && history[k].start < now; k++) {
        const interval = history[k];
        // One part running successive actions on its own machine is normal.
        // A queue annotation describes a different part holding this resource.
        if (job.piece === interval.piece) continue;
        const blocker = steps[interval.i];
        if (conflicts.length === conflictLimit) { conflictsTruncated = true; return; }
        const entry = {piece: job.piece, stepId: step.id, name: step.name, resource: resourceNames[r],
          start: Math.max(readyAt, interval.start) / ticks, end: Math.min(now, interval.end) / ticks,
          readyAt: readyAt / ticks, actualStart: now / ticks,
          kind: 'conflict', blockerPiece: interval.piece, blockerStepId: blocker.id, blockerName: blocker.name};
        if (parallel) entry.station = job.station + 1;
        conflicts.push(entry);
      }
    }
  }
  function finish({job, i}) {
    const s = steps[i];
    if (s.handoff !== 'none') {
      job.transfers.set(i, now);
    }
    for (const claim of s.claims) {
      const r = stationResources[job.station][claim];
      if (s.handoff === 'direct') resources[r].heldFor = s.target;
      else release(r);
    }
    for (const g of s.downstream)
      if (--job.remaining[g] === 0) ready.push({job, g, wokenBy: -1, readyAt: now});
    if (--job.unfinished === 0) {
      const output = {piece: job.piece, time: now / ticks};
      if (parallel) {
        output.station = job.station + 1;
        freeStations.push(job.station);
      }
      outputs.push(output);
    }
  }
  function start(candidate) {
    const {job, g, wokenBy} = candidate, group = groups[g];
    if (wokenBy !== -1) resources[wokenBy].waking = false;
    candidate.wokenBy = -1;
    const claims = stationResources[job.station];
    const blockedClaim = group.resources.find(claim => {
      const r = claims[claim];
      const {owner, heldFor} = resources[r];
      return owner && !(owner === job && heldFor === g);
    });
    if (blockedClaim !== undefined) resources[claims[blockedClaim]].wait.push(candidate);
    else {
      for (const i of group.incomingTransfers) {
        const s = steps[i], since = job.transfers.get(i);
        job.transfers.delete(i);
        if (s.handoff === 'direct') {
          for (const claim of s.claims) {
            const r = claims[claim];
            if (now > since) event(job, s, since, now, 'hold', resourceNames[r]);
            release(r);
          }
        } else if (now > since) {
          const buffer = s.buffer || (s.name + ' · 缓存');
          event(job, s, since, now, 'buffer', parallel ? stationLabels[job.station] + ' · ' + buffer : buffer);
        }
      }
      recordConflicts(job, g, candidate.readyAt);
      for (const i of group.members) {
        const s = steps[i], end = now + s.duration;
        for (const claim of s.claims) {
          const r = claims[claim];
          const resource = resources[r];
          resource.owner = job;
          resource.heldFor = -1;
          resource.since = now;
          resource.step = i;
          event(job, s, now, end, 'work', resourceNames[r]);
        }
        ends.push({job, i, time: end});
      }
    }
    if (wokenBy !== -1) wake(wokenBy);
  }
  while (outputs.length < quantity) {
    now = Math.min(nextArrival, ends.first?.time ?? Infinity);
    if (!Number.isFinite(now))
      throw new Error('直接交接导致资源互相等待，请检查交接对象或设置缓存。 / Direct handoffs are deadlocked. Review handoff targets or add a buffer.');
    if (nextArrival === now) {
      arrived = feed === 0 ? quantity : Math.min(quantity, arrived + feedQuantity);
      nextArrival = arrived < quantity ? nextArrival + feed : Infinity;
    }
    do {
      while (ends.first?.time === now) finish(ends.pop());
      dispatch();
      if (ready.first) start(ready.pop());
    } while (ready.first || ends.first?.time === now);
  }
  return {events, outputs, conflicts, conflictsTruncated};
}

// Observe a longer run and reject periods faster than the resource or feed
// capacity. In parallel mode, an unassigned part waits for a free station,
// so a full arrival queue continues to behave the same after the last arrival.
function capacityFloor(model) {
  const {stationCount,sharedClaims,steps} = model;
  const loads = new Array(model.resourceNames.length).fill(0);
  for (const step of steps)
    for (const r of step.claims) loads[r] += step.duration;
  // Express the capacity floor over stationCount parts to keep tick comparisons exact.
  const resourceFloor = loads.reduce((max, load, i) =>
    Math.max(max, load * (sharedClaims.has(i) ? stationCount : 1)), 0);
  const isolatedTime = stationCount > 1 ? Math.round(simulate(model,1,false).outputs[0].time * ticks) : 0;
  return Math.max(resourceFloor, isolatedTime);
}
function estimate(model, floor, actualOutputs = []) {
  const unknown = (zh, en) => ({steady: null, steadyReason: {zh, en}});
  const {stationCount,sharedClaims,feed,feedQuantity,steps} = model;
  const parallel = stationCount > 1;
  const cost = steps.reduce((sum, step) => sum + step.duration, 0);
  const capacityPerPiece = floor / stationCount;
  const feedPerPiece = feed / feedQuantity;
  const lowerBound = Math.max(capacityPerPiece, feedPerPiece);
  const cycle = (period, count, intervals = []) => ({
    steady: {value: period / (count * ticks), period: period / ticks, count, intervals: intervals.map(gap => gap / ticks)}, steadyReason: null,
  });
  const singleStep = steps.length === 1;
  if ((cost === 0 || singleStep) && (feedQuantity === 1 || feed === 0)) {
    const parallelBurst = parallel && cost > feed * stationCount && steps[0].claims.every(claim => !sharedClaims.has(claim));
    if (!parallelBurst) return cycle(lowerBound, 1, [lowerBound]);
    const intervals = [...Array(stationCount - 1).fill(feed), cost - (stationCount - 1) * feed];
    return cycle(cost, stationCount, intervals);
  }
  if (cost === 0 || singleStep) {
    const stations = steps[0].claims.some(claim => sharedClaims.has(claim)) ? 1 : stationCount;
    const last = Math.ceil(feedQuantity / stations) * cost;
    if (last <= feed) {
      const intervals = Array.from({length:Math.min(feedQuantity, maxObservedPeriod)}, (_, index) =>
        index === 0 ? feed - last + cost : index % stations === 0 ? cost : 0);
      return cycle(feed, feedQuantity, intervals);
    }
  }
  const limit = Math.min(2048, Math.floor(maxCycleTimeJobs / model.steps.length));
  // A batch that fully exits before the next release has an exact repeating period.
  // This also handles bursts longer than the general periodic-observation window.
  if (!singleStep && feedQuantity > 1 && feed > 0 && feedPerPiece >= capacityPerPiece) {
    const drainedCycle = outputs => {
      const last = Math.round(outputs[feedQuantity - 1]?.time * ticks);
      if (last < feed || (last === feed && outputs.slice(0, feedQuantity).every(output => output.piece <= feedQuantity))) {
        const intervals = outputs.slice(0, Math.min(feedQuantity, maxObservedPeriod)).map((output, index) =>
          Math.round(output.time * ticks) - (index === 0 ? last - feed : Math.round(outputs[index - 1].time * ticks)));
        return cycle(feed, feedQuantity, intervals);
      }
    };
    const observed = drainedCycle(actualOutputs);
    if (observed) return observed;
    if (feedQuantity > actualOutputs.length && feedQuantity <= limit && Number.isSafeInteger(cost * feedQuantity)) {
      try {
        const independent = drainedCycle(simulate(model, feedQuantity, false).outputs);
        if (independent) return independent;
      } catch (error) {
        if (!String(error.message).includes('Direct handoffs are deadlocked')) throw error;
      }
    }
  }
  if (singleStep && feedQuantity >= limit) return cycle(lowerBound, 1, [lowerBound]);
  if (limit < 64) return unknown(`${maxCycleTimeJobs} 个动作实例的上限仅容许模拟 ${limit} 件，稳态验证至少需要 64 件。`,
    `The ${formattedJobLimit}-instance limit permits ${limit} pieces. The steady-state check needs at least 64.`);
  let n = Math.min(limit, 128), width = 0;
  while (true) {
    const lastArrival = arrivalTicks(n - 1, feed, feedQuantity);
    if (!Number.isSafeInteger(cost * n + lastArrival))
      return unknown('长批次模拟超出微秒时间轴的精确范围。', 'The long-run simulation exceeds the microsecond time range.');
    let out;
    try { out = simulate(model, n, false).outputs; } catch (error) {
      if (!String(error.message).includes('Direct handoffs are deadlocked')) throw error;
      return unknown('独立长批次模拟中的直接交接发生资源死锁。', 'Direct handoffs deadlocked in the independent long run.');
    }
    const elapsed = out.map(o => Math.round(o.time * ticks));
    const supplied = parallel ? n - stationCount :
      feed ? elapsed.filter(t => t <= lastArrival).length : n;
    const lo = Math.floor(supplied / 4);
    const hi = Math.min(supplied - 1, Math.floor(supplied * (!parallel && feed ? 0.95 : 0.75)));
    width = Math.max(0, hi - lo);
    for (let count = 1; count <= maxObservedPeriod && 12 * count <= width; count++) {
      const span = elapsed[hi] - elapsed[hi - count];
      if (span / count < lowerBound) continue;
      let same = true;
      for (let i = lo + count + 1; i <= hi; i++) {
        if (elapsed[i] - elapsed[i - 1] !== elapsed[i - count] - elapsed[i - count - 1]) {
          same = false; break;
        }
      }
      if (same) {
        const intervals = Array.from({length:count},(_,i) => elapsed[hi-count+i+1]-elapsed[hi-count+i]);
        return cycle(span, count, intervals);
      }
    }
    if (n === limit) break;
    n = Math.min(n * 2, limit);
  }
  // Identical one-step jobs use all available independent stations whenever
  // the queue is nonempty, so the mean is exact even when a burst is too
  // large to observe its complete sequence of output intervals.
  if (singleStep) return cycle(lowerBound, 1, [lowerBound]);
  if (width < 12) return unknown('已独立模拟 ' + n + ' 件，排除启停阶段后仅剩 ' + width + ' 个间隔，至少需 12 个。',
    'After startup and drain were excluded, the ' + n + '-piece run yielded only ' + width + ' intervals. At least 12 are required.');
  return unknown('已独立模拟 ' + n + ' 件，在 ' + width + ' 个有效出件间隔中未识别到持续重复的稳态周期。',
    'No persistent steady cycle was found in ' + width + ' eligible output intervals of the ' + n + '-piece independent run.');
}
function estimateCapacity(model, floor, current) {
  const idealFeed = Math.ceil(floor / model.stationCount);
  if (current.steady?.value === floor / (model.stationCount * ticks)) return current;
  const paced = model.feed === idealFeed && model.feedQuantity === defaultCycleTimeFeedQuantity ? current
    : estimate({...model,feed:idealFeed,feedQuantity:defaultCycleTimeFeedQuantity},floor);
  // Feed at the capacity bound to regularize arrivals. The bound alone is
  // never shown: the resulting throughput must be observed with all claims enforced.
  if (paced.steady?.value === idealFeed / ticks) return paced;
  const saturated = model.feed === 0 ? current : estimate({...model,feed:0},floor);
  return [saturated,current].reduce((best, candidate) =>
    candidate.steady && (!best.steady || candidate.steady.value < best.steady.value) ? candidate : best, paced);
}
export function run(config) {
  const model = compile(config);
  if (model.errors.length) throw new Error(model.errors[0].message + ' / ' + model.errors[0].en);
  const result = simulate(model, model.quantity, true);
  const outputs = result.outputs;
  const first = outputs[0].time, total = outputs[outputs.length - 1].time;
  const mean = outputs.length === 1 ? null : (total - first) / (outputs.length - 1);
  const floor = capacityFloor(model);
  const current = estimate(model, floor, outputs);
  const capacity = estimateCapacity(model, floor, current);
  return {...result, first, total, mean, ...current, capacity:capacity.steady, capacityReason:capacity.steadyReason};
}
export function savedSyncGroups(config) {
  const groups = new Map();
  config.steps.forEach((step,index) => {
    const name=clean(step.sync);
    if(!name) return;
    if(!groups.has(name)) groups.set(name,[]);
    groups.get(name).push({step,label:(index+1)+' · '+step.name});
  });
  return [...groups].filter(([,members])=>members.length>1);
}

export function validate(config) {
  return compile(config).errors
}

export default { run, validate, savedSyncGroups }
