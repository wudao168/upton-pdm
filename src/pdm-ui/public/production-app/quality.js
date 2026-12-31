/* Used by both the bundled Android 9 WebView and the phone scan page. */
(function () {
  'use strict';
  var base = '/api/production-mobile/inspections';
  var styles = new URL('quality.css', document.currentScript && document.currentScript.src || document.baseURI).href;
  var types = '.pdf,.png,.jpg,.jpeg,.xlsx,.xls,.csv,.zip,.txt,.docx';
  function esc(value) {
    return String(value == null ? '' : value).replace(/[&<>"']/g, function (s) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[s];
    });
  }
  function standard(item) {
    if (item.type === 'check') return '请确认实际结果';
    return (item.type === 'spread' ? '极差 ≤ ' : item.type === 'range' ? item.min + ' 至 ' : '≤ ') + item.max + ' ' + (item.unit || '');
  }
  function measure(item, field) {
    if (item.type === 'check') {
      var choice = field.querySelector('input:checked');
      return { numbers: [], passed: choice ? choice.value === 'pass' : null, ok: choice ? choice.value === 'pass' : null };
    }
    var raw = field.querySelector('input').value.trim();
    var parts = raw ? raw.split(/[,\s，、;；]+/) : [];
    var spread = item.type === 'spread';
    if ((spread ? parts.length < 2 || parts.length > 200 : parts.length !== 1) ||
        parts.some(function (part) { return !/^[+-]?(?:\d+(?:\.\d*)?|\.\d+)$/.test(part) || !isFinite(Number(part)); })) {
      return { ok: null, error: spread ? '请填写 2 至 200 个数值，用空格或逗号分开' : '请填写一个数值' };
    }
    var numbers = parts.map(Number);
    var value = spread ? Number((Math.max.apply(null, numbers) - Math.min.apply(null, numbers)).toPrecision(14)) : numbers[0];
    return { numbers: numbers, passed: null, spread: spread ? value : null,
      ok: value <= item.max && (item.type !== 'range' || value >= item.min) };
  }
  function option(index, label) { return '<option value="' + index + '">' + esc(label) + '</option>'; }
  function button(action, label, css) {
    return '<button type="button" data-do="' + action + '" class="' + (css || '') + '">' + esc(label) + '</button>';
  }
  function summary(row) {
    if (!row.lotId) return row.code + ' · ' + row.name;
    return [row.projectCode, row.route === 'Self' ? '自制' : '外协', row.drawingNumber, row.revision, row.partName, row.packageNumber,
      '批次 ' + row.lotId.slice(0, 8), row.workstationName, (row.sourceKind === 'ReworkReceived' ? '待复检 ' : '待检 ') + row.remainingQuantity + ' ' + (row.unit || '')].filter(Boolean).join(' · ');
  }
  function fileData(file) {
    return new Promise(function (resolve, reject) {
      var reader = new FileReader();
      reader.onload = function () { resolve({ name: file.name, data: reader.result.split(',')[1] }); };
      reader.onerror = reader.onabort = function () { reject(new Error('附件读取失败，请重新选择。')); };
      reader.readAsDataURL(file);
    });
  }
  function open(options) {
    var incoming = options.kind === 'incoming', title = incoming ? '来料检验' : '装配自检';
    var target = options.task, projectId, details, templates, rechecks, original, template, items, remaining;
    var activeTemplate = '', replaceTemplate = null;
    var busy = false, closed = false, dirty = false, pending, stream, cameraTarget, attachments = {}, saved, retry;
    var previousFocus = document.activeElement;
    var host = document.createElement('div');
    host.className = 'production-inspection-host';
    host.style.cssText = 'position:fixed;top:0;left:0;bottom:0;right:0;z-index:2147483646;background:#eef4f0';
    var root = host.attachShadow({ mode: 'open' });
    root.innerHTML = '<link rel="stylesheet" href="' + esc(styles) + '">' +
      '<div class="workspace" role="dialog" aria-modal="true" aria-label="' + title + '">' +
      '<header>' + button('back', '返回') + '<strong>' + title + '</strong></header>' +
      '<main id="content"></main><p role="alert" id="error" hidden></p><footer id="footer" hidden></footer>' +
      '<div id="camera" hidden><video autoplay playsinline muted></video><div class="row">' + button('cancel-photo', '取消') + button('capture', '拍摄', 'primary') + '</div></div>' +
      '<div id="confirm" hidden><div><p>已填写的内容尚未保存，确定放弃？</p><div class="row">' +
      button('stay', '继续填写') + button('leave', '放弃填写') + '</div></div></div></div>';
    document.body.appendChild(host);
    var app = document.getElementById('app');
    if (app) app.setAttribute('inert', '');
    function id(name) { return root.getElementById(name); }
    var content = id('content'), footer = id('footer');
    function status(message) {
      id('error').textContent = message || '';
      id('error').hidden = !message;
    }
    function stopCamera() {
      cameraTarget = null;
      if (stream) stream.getTracks().forEach(function (track) { track.stop(); });
      stream = null;
      root.querySelector('video').srcObject = null;
      id('camera').hidden = true;
    }
    function destroy() {
      closed = true;
      stopCamera();
      host.remove();
      document.removeEventListener('visibilitychange', pauseCamera);
      if (app) app.removeAttribute('inert');
      if (previousFocus && previousFocus.isConnected) previousFocus.focus();
    }
    function pauseCamera() { if (document.hidden) stopCamera(); }
    document.addEventListener('visibilitychange', pauseCamera);
    function finish() { destroy(); options.onClose(saved); }
    function back() {
      if (!id('camera').hidden) { stopCamera(); return; }
      if (!id('confirm').hidden) { id('confirm').hidden = true; replaceTemplate = null; return; }
      if (busy) return;
      if (dirty || pending) {
        id('confirm').querySelector('p').textContent = pending ? '提交结果未确认，请优先重试核实。确定离开并放弃本次重试？' : '已填写的内容尚未保存，确定放弃？';
        id('confirm').hidden = false; return;
      }
      if (target && !options.task && !saved) { target = null; invoke(list); }
      else finish();
    }
    function show(text, action) {
      content.innerHTML = text;
      content.scrollTop = 0;
      footer.innerHTML = action || '';
      footer.hidden = !action;
      status('');
    }
    async function invoke(fn) {
      if (busy || closed) return;
      busy = true;
      status('');
      try { await fn(); }
      catch (e) {
        if (closed) return;
        status(e && /[\u3400-\u9fff]/.test(e.message) ? e.message : '操作未完成，请检查网络后重试。');
        if (retry) showRetry();
      } finally { busy = false; }
    }
    function showRetry() {
      content.innerHTML = '<p>暂时无法读取' + title + '任务。</p>' + button('reload', '重新读取');
    }
    var rows = [];
    async function list() {
      retry = list;
      show('<p role="status">正在读取' + title + '任务…</p>');
      rows = await options.api(base + (incoming ? '/incoming' : '/projects'));
      if (closed) return;
      retry = null;
      var placeholder = incoming ? '项目号、图号或零件名称' : '项目号或名称';
      show('<div class="row"><input type="search" id="search" aria-label="搜索' + title + '" placeholder="' +
        placeholder + '">' + button('refresh', '刷新') + '</div><div id="results"></div>');
      filter();
    }
    function filter() {
      var query = id('search').value.trim().toLowerCase();
      var html = rows.map(function (row, index) {
        var text = summary(row);
        return text.toLowerCase().indexOf(query) >= 0 ? button('row:' + index, text, 'task') : '';
      }).join('');
      id('results').innerHTML = html || '<p>' + (query ? '没有匹配项，请调整搜索内容。' :
        incoming ? '当前没有可办理的待检批次，请核对收料状态和工位。' : '当前没有可自检的项目，请核对项目授权。') + '</p>';
    }
    async function load() {
      retry = load;
      projectId = incoming ? target.projectId : target.id;
      if (!projectId) throw new Error('缺少项目编号，请刷新后重新选择。');
      show('<p role="status">正在读取检验项目…</p>');
      details = await options.api(base + '/projects/' + projectId + '?mobile=true');
      if (closed) return;
      retry = null;
      if (incoming ? !details.canIncoming : !details.canAssemble) {
        show('<p>当前账号无权在此项目办理' + title + '，请核对授权。</p>'); return;
      }
      templates = details.templates.filter(function (t) { return t.kind === options.kind; });
      var linked = new Map();
      details.records.forEach(function (r) {
        if (r.originalId) linked.set(r.originalId, (linked.get(r.originalId) || 0) + r.quantity);
      });
      remaining = function (record) { return Number((record.failedQuantity - (linked.get(record.id) || 0)).toPrecision(14)); };
      rechecks = details.records.filter(function (r) {
        return !r.qualified && remaining(r) > 0 && r.kind === options.kind && r.disposition === 'rework' &&
          (!incoming || r.lotId === target.lotId);
      });
      var returned = incoming && target.sourceKind === 'ReworkReceived';
      var choices = returned ? '' : templates.map(function (t, index) {
        return option('t' + index, (t.station ? t.station + ' · ' : '') + t.name + ' v' + t.version);
      }).join('');
      if (incoming && !templates.length && (!returned || !rechecks.length)) choices = option('quick', '按数量检验');
      choices += rechecks.map(function (r, i) {
        return option('r' + i, '复检 · ' + r.station + ' · ' + (r.template ? r.template.name : '按数量检验') + ' · ' + r.createdAt.slice(0, 10) +
          (incoming ? ' · 剩余 ' + remaining(r) : '') + ' · ' + r.id.slice(0, 6));
      }).join('');
      var header = '<div class="summary">' + esc(summary(target)) + '</div>';
      if (!choices) { show(header + (returned ? '<p>请核对该批次原不合格记录及复检数量。</p>' : '<p>本项目尚无装配模板，请先在项目质量页配置。</p>')); return; }
      show(header + '<form novalidate><fieldset id="fields"><label>检验模板' + (rechecks.length ? ' / 复检记录' : '') +
        '<select id="template">' + (templates.length > 1 || !incoming && !templates.length ? option('', '请选择') : '') + choices +
        '</select></label><div id="entry"></div></fieldset></form>');
      renderEntry();
    }
    function attachmentsFor(key) {
      return '<div class="attachments" data-slot="' + key + '"><div class="row">' + button('photo', '拍照') + button('file', '添加附件') +
        '<input type="file" hidden accept="' + types + '"><input type="file" hidden accept="image/*" capture="environment"></div><div class="files"></div></div>';
    }
    function renderEntry() {
      var value = id('template').value;
      activeTemplate = value;
      dirty = false;
      pending = null;
      attachments = {};
      status('');
      if (!value) { id('entry').innerHTML = ''; footer.hidden = true; return; }
      original = value[0] === 'r' ? rechecks[Number(value.slice(1))] : null;
      if (original && original.issuePending) {
        id('entry').innerHTML = '<p>原记录的质量问题待关联，请由原提交人重试。</p>' + button('link-issue', '重试关联');
        footer.hidden = true;
        return;
      }
      template = original ? original.template : value === 'quick' ? null : templates[Number(value.slice(1))];
      items = template ? template.items : [];
      var station = original ? original.station : template && template.station || (incoming ? target.workstationName : '');
      var rejected = target.kind === 'Rework' || target.kind === 'Scrap';
      var quantity = original ? Math.min(remaining(original), target.remainingQuantity) : target.quantity || target.remainingQuantity;
      var html = original ? '<p class="info">复检保留原合格项，请重新填写未通过项。</p>' : '';
      html += '<label>工站<input id="station" maxlength="100" value="' + esc(station) + '"' + (station ? ' readonly' : ' required') + '></label>';
      html += items.map(function (item, i) {
        var prior = original && original.values[i];
        var inherited = prior && prior.qualified;
        var input = item.type === 'check' ?
          '<div class="row"><label class="choice"><input type="radio" name="check' + i + '" value="pass">通过</label>' +
          '<label class="choice"><input type="radio" name="check' + i + '" value="fail">不通过</label></div>' :
          '<input type="text" aria-label="' + esc(item.name) + '" ' + (item.type === 'spread' ?
            'placeholder="至少两个数值，用空格或逗号分开" maxlength="4000"' : 'inputmode="decimal" placeholder="填写实测值" maxlength="32"') + '>';
        return '<div class="item" id="item' + i + '"><strong>' + (i + 1) + '. ' + esc(item.name) +
          '</strong><div class="meta">' + esc(standard(item)) + (item.attachmentRequired ? ' · 需附凭证' : '') + '</div>' +
          (inherited ? '<p class="good">原记录通过 · ' + esc(item.type === 'check' ? '已确认' : prior.numbers.join('、')) + '</p>' :
            input + '<output aria-live="polite"></output>' + attachmentsFor(i)) + '</div>';
      }).join('');
      if (incoming) {
        html += '<div class="row"><label>本次检验数<input type="number" step="any" inputmode="decimal" id="quantity" min="0" max="' + esc(target.remainingQuantity) + '" value="' +
          esc(quantity) + '"></label><label>不合格数<input type="number" step="any" min="0" inputmode="decimal" id="failed" value="' +
          esc(rejected ? quantity : 0) + '"></label></div>';
      }
      html += '<label id="handling">不合格处置<select id="disposition">' +
        (incoming ? option('', '请选择处置方式') : '') + option('rework', '返工') + option('scrap', '报废') + '</select></label>';
      html += '<label><span id="note-label">备注（选填）</span><textarea id="remark" maxlength="1000" rows="2"></textarea></label>' +
        '<div class="meta">整单附件 · 每份最多 5 MB，合计 10 MB，最多 10 份</div>' + attachmentsFor('all');
      id('entry').innerHTML = html;
      if (incoming && rejected) id('disposition').value = target.kind === 'Scrap' ? 'scrap' : 'rework';
      footer.innerHTML = '<div id="result" role="status"></div>' + button('submit', original ? '提交复检' : '提交' + title, 'primary');
      footer.hidden = false;
      evaluate();
    }
    function evaluate() {
      var values = [], error = '', failedItem = false, completed = 0;
      items.forEach(function (item, i) {
        var prior = original && original.values[i];
        var files = attachments[i] || [];
        if (prior && prior.qualified) {
          values.push({ numbers: prior.numbers, passed: prior.passed, files: [] });
          completed++; return;
        }
        var field = id('item' + i), result = measure(item, field), output = field.querySelector('output');
        output.className = result.ok === null ? '' : result.ok ? 'good' : 'bad';
        output.textContent = result.ok === null ? '' : (result.spread == null ? '' : '极差 ' + result.spread + ' · ') + (result.ok ? '合格' : '不合格');
        if (result.ok === null) error = error || item.name + ' · ' + (result.error || '请选择是否通过');
        else if (item.attachmentRequired && !files.length) error = error || item.name + ' · 请拍照或添加附件';
        else completed++;
        if (result.ok === false) failedItem = true;
        values.push({ numbers: result.numbers, passed: result.passed, files: files });
      });
      var total = incoming ? Number(id('quantity').value) : 1;
      var failed = incoming ? Number(id('failed').value) : failedItem ? 1 : 0;
      var disposition = failed > 0 ? id('disposition').value : '';
      id('handling').hidden = !(failed > 0);
      var station = id('station').value.trim(), remark = id('remark').value.trim();
      if (!station) error = '请填写工站。';
      if (incoming) {
        var whole = /^(001|002|003|007|008|010|011|EA|PCS|PC|个|件|只|台|双|片|支|组|套)$/i.test(target.unit);
        if (!(total > 0 && total <= target.remainingQuantity)) error = error || '检验数应大于零且不超过可检数量。';
        if (original && total > remaining(original)) error = error || '复检数量超过原记录剩余返工数。';
        if (!id('failed').value || !(failed >= 0 && failed <= total)) error = error || '请填写零至本次检验数之间的不合格数。';
        if (whole && (!Number.isInteger(total) || !Number.isInteger(failed))) error = error || '该单位须填写整数。';
        if (failedItem && !(failed > 0)) error = error || '实测不合格，请填写不合格数。';
        if (failed > 0 && !disposition) error = error || '请选择不合格处置方式。';
      }
      if (failed > 0 && !details.canReportIssue) error = '无权登记不合格问题，请联系管理员核对质量问题上报权限。';
      if (failed > 0 && !remark) error = error || '请填写不合格原因。';
      id('note-label').textContent = failed > 0 ? '不合格原因（必填）' : '备注（选填）';
      var count = items.length ? '已填 ' + completed + '/' + items.length + ' 项' : '';
      var outcome = incoming ? (failedItem && failed === 0 ? '请填写不合格数' :
        total > 0 && total >= failed ? '合格 ' + Number((total - failed).toPrecision(14)) + ' · 不合格 ' + failed : '请核对数量') :
        failedItem ? '不合格' : completed === items.length ? '合格' : '';
      id('result').textContent = [count, outcome].filter(Boolean).join('　');
      id('result').className = failedItem || failed > 0 ? 'bad' : '';
      return { error: error, request: { mobile: true, kind: options.kind, templateId: template && template.id,
        templateVersion: template ? template.version : 0, originalId: original && original.id, station: station, values: values,
        files: attachments.all || [], remark: remark, releasePackageId: incoming ? target.releasePackageId : null,
        lotId: incoming ? target.lotId : null, workstationId: incoming ? target.workstationId : null,
        sourceKind: incoming ? target.sourceKind : undefined, quantity: total, failedQuantity: failed, disposition: disposition } };
    }
    async function submit() {
      if (!pending) {
        var result = evaluate();
        if (result.error) { status(result.error); return; }
        pending = result.request;
        pending.requestId = options.uuid();
      }
      var send = footer.querySelector('button');
      send.disabled = true;
      id('fields').disabled = true;
      send.textContent = '正在提交…';
      try {
        var record = await options.api(base + '/projects/' + projectId + '/records', 'POST', pending);
        if (closed) return;
        if (!record || !record.id) throw new Error('未收到提交结果，请重试核实。');
        saved = record;
      } catch (err) {
        if (closed) return;
        if (err.status >= 400 && err.status < 500 && err.status !== 408) {
          pending = null;
          id('fields').disabled = false;
          send.textContent = original ? '提交复检' : '提交' + title;
        } else {
          send.textContent = '核对并重试';
          status('提交结果尚未确认，重试将使用原操作编号。');
          send.disabled = false;
          return;
        }
        send.disabled = false;
        throw err;
      }
      pending = null; attachments = {}; dirty = false;
      receipt();
    }
    function receipt() {
      var note = incoming ? '合格待领料 ' + Number((saved.quantity - saved.failedQuantity).toPrecision(14)) + ' · 不合格 ' + saved.failedQuantity : saved.qualified ? '自检合格' : '自检不合格';
      show('<div class="summary"><strong>' + (saved.issuePending ? '记录已保存，质量问题待关联，请勿重复提交。' : '检验记录已保存') +
        '</strong><p>' + esc(note) + '</p><p>' + esc(summary(target)) + '</p></div>' +
        (saved.issuePending ? button('link-issue', '重试关联质量问题') : ''), button('finish', '完成', 'primary'));
    }
    async function linkIssue() {
      var record = await options.api(base + '/projects/' + projectId + '/records/' + (saved || original).id + '/link-issue', 'POST');
      if (closed) return;
      if (record.issuePending) throw new Error('问题仍待关联，请稍后重试。');
      if (saved) { saved = record; receipt(); }
      else { original.issuePending = false; renderEntry(); }
    }
    function showFiles(key) {
      root.querySelector('[data-slot="' + key + '"] .files').innerHTML = attachments[key].map(function (file, i) {
        return '<div class="row"><span>' + esc(file.name) + '</span>' + button('remove:' + i, '移除', 'remove') + '</div>';
      }).join('');
      dirty = true; evaluate();
    }
    async function addFile(key, file) {
      if (!file || closed) return;
      var ext = file.name.substring(file.name.lastIndexOf('.')).toLowerCase();
      if (file.name.length > 200 || types.split(',').indexOf(ext) < 0) throw new Error('请选用 JPG、PNG、PDF、Word、Excel、CSV、ZIP 或 TXT 文件，名称不超过 200 字。');
      if (!file.size || file.size > 5 * 1024 * 1024) throw new Error('文件不能为空或超过 5 MB，请重新选择。');
      var total = file.size, count = 1;
      Object.keys(attachments).forEach(function (k) {
        attachments[k].forEach(function (f) {
          total += Math.floor(f.data.replace(/=+$/, '').length * 3 / 4);
          count++;
        });
      });
      if (count > 10 || total > 10 * 1024 * 1024) throw new Error('整单最多 10 份附件，合计不超过 10 MB。');
      var data = await fileData(file);
      if (closed) return;
      if (!attachments[key]) attachments[key] = [];
      attachments[key].push(data);
      showFiles(key);
    }
    function jpeg(source, width, height) {
      var canvas = document.createElement('canvas'), scale = Math.min(1, 2048 / Math.max(width, height));
      canvas.width = Math.round(width * scale); canvas.height = Math.round(height * scale);
      canvas.getContext('2d').drawImage(source, 0, 0, canvas.width, canvas.height);
      return new Promise(function (resolve, reject) {
        canvas.toBlob(function (blob) {
          if (!blob) { reject(new Error('照片保存失败，请重新拍摄。')); return; }
          resolve(new File([blob], '检验照片-' + Date.now() + '.jpg', { type: 'image/jpeg' }));
        }, 'image/jpeg', 0.88);
      });
    }
    async function photoInput(file) {
      if (file.type === 'image/jpeg' && file.size <= 5 * 1024 * 1024) return file;
      var url = URL.createObjectURL(file), image = new Image();
      try {
        await new Promise(function (resolve, reject) {
          image.onload = resolve;
          image.onerror = function () { reject(new Error('无法读取照片，请改用 JPG 或 PNG。')); };
          image.src = url;
        });
        return await jpeg(image, image.naturalWidth, image.naturalHeight);
      } finally { URL.revokeObjectURL(url); }
    }
    async function camera(slot) {
      if (!window.ProductionNative) { slot.querySelector('[capture]').click(); return; }
      if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) throw new Error('相机不可用，请通过添加附件选择照片。');
      cameraTarget = slot.dataset.slot;
      var media;
      try { media = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: 'environment' }, width: { ideal: 1920 } }, audio: false }); }
      catch (_) { stopCamera(); throw new Error('无法开启相机，请检查相机权限或通过附件添加照片。'); }
      if (closed || cameraTarget === null) { media.getTracks().forEach(function (track) { track.stop(); }); return; }
      stream = media;
      root.querySelector('video').srcObject = stream;
      id('camera').hidden = false;
    }
    async function capture() {
      var video = root.querySelector('video'), key = cameraTarget;
      if (!video.videoWidth || !video.videoHeight) return;
      var photo = jpeg(video, video.videoWidth, video.videoHeight);
      stopCamera();
      await addFile(key, await photo);
    }
    root.addEventListener('click', function (event) {
      var control = event.target.closest('button');
      if (!control) return;
      var key = control.dataset.do, slot = control.closest('[data-slot]');
      if (key === 'back') { back(); return; }
      invoke(async function () {
        if (key === 'leave' && replaceTemplate !== null) {
          id('template').value = replaceTemplate;
          id('confirm').hidden = true; replaceTemplate = null;
          renderEntry();
        } else if (key === 'leave' || key === 'finish') finish();
        else if (key === 'stay') { id('confirm').hidden = true; replaceTemplate = null; }
        else if (key === 'refresh') await list();
        else if (key === 'reload') await retry();
        else if (key.indexOf('row:') === 0) { target = rows[Number(key.slice(4))]; await load(); }
        else if (key === 'submit') await submit();
        else if (key === 'link-issue') await linkIssue();
        else if (key === 'file') slot.querySelector('input').click();
        else if (key === 'photo') await camera(slot);
        else if (key === 'capture') await capture();
        else if (key === 'cancel-photo') stopCamera();
        else if (key.indexOf('remove:') === 0) {
          attachments[slot.dataset.slot].splice(Number(key.slice(7)), 1);
          showFiles(slot.dataset.slot);
        }
      });
    });
    root.addEventListener('keydown', function (e) {
      e.stopPropagation();
      if (e.key === 'Escape') back();
    });
    root.addEventListener('submit', function (e) { e.preventDefault(); });
    root.addEventListener('input', function (e) {
      if (e.target.id === 'search') { filter(); return; }
      if (e.target.id === 'template' || e.target.type === 'file') return;
      dirty = true; status(''); evaluate();
    });
    root.addEventListener('change', function (e) {
      var input = e.target;
      if (input.id === 'template') {
        if (busy) { input.value = activeTemplate; return; }
        if (dirty) {
          replaceTemplate = input.value; input.value = activeTemplate;
          id('confirm').querySelector('p').textContent = '切换模板将清空已填内容和附件，确定放弃？';
          id('confirm').hidden = false;
        } else renderEntry();
        return;
      }
      if (input.type === 'file' && input.files.length) {
        var key = input.closest('[data-slot]').dataset.slot, file = input.files[0];
        input.value = '';
        invoke(async function () { await addFile(key, input.hasAttribute('capture') ? await photoInput(file) : file); });
      }
    });
    invoke(target ? load : list);
    return { destroy: destroy, back: back };
  }
  window.ProductionInspection = { open: open };
})();
