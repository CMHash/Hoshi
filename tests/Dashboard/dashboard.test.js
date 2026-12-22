// Loads the REAL configPage.html in a headless DOM against a mocked Jellyfin client.
const { JSDOM } = require('jsdom');
const fs = require('fs');
const html = fs.readFileSync(process.argv[2], 'utf8');
let pass = 0, fail = 0;
const ok = (n, c, d) => { if (c) { pass++; console.log('  ok    ' + n); } else { fail++; console.log('  FAIL  ' + n + '  ' + (d || '')); } };
const tick = (ms = 20) => new Promise(r => setTimeout(r, ms));

async function boot(overrides = {}, opts = {}) {
  const calls = [];
  const alerts = [];
  const cfg = Object.assign({
    Profile: 'cinema', DuckDepthDb: 9, Keep21Track: true, KeepOriginalFile: false, RemuxToMkv: true, Workers: 1, Language: 'eng',
    Extensions: 'mkv,mp4', AllLibraries: true, SelectedLibraryIds: [], SimulationMode: true, RefreshLibraryAfterRun: true,
    FreeSpaceHeadroomGb: 1, FfmpegPath: '', FfprobePath: '', StateFilePath: '', SampleFolder: '', DashboardSounds: false,
    DefaultAudio: 'stereo', DisableDefaultSubtitles: false, AlsoDisableForcedSubtitles: false, UseMkvPropEdit: true, MkvPropEditPath: '',
  }, overrides);
  const dom = new JSDOM(html, { runScripts: 'dangerously', pretendToBeVisual: true, url: 'http://localhost/', beforeParse(w) {
    w.confirm = () => true;
    w.Dashboard = { showLoadingMsg() {}, hideLoadingMsg() {}, alert(m) { alerts.push(m); }, processPluginConfigurationUpdateResult() {} };
    w.ApiClient = {
      getUrl: p => '/' + p, accessToken: () => 't',
      getPluginConfiguration: async () => JSON.parse(JSON.stringify(cfg)),
      updatePluginConfiguration: async (id, c) => {
        calls.push(['SAVE', JSON.parse(JSON.stringify(c))]);
        if (opts.saveFails) throw new Error('boom');
        Object.assign(cfg, c);
      },
      ajax: async o => {
        const path = o.url.replace(/^\//, '');
        calls.push([o.type + ' ' + path, o.data ? JSON.parse(o.data) : undefined]);
        if (path === 'Hoshi/Libraries') return [{ Id: 'a1', Name: 'Movies', Type: 'movies', Locations: ['/m'] }];
        if (path.startsWith('Hoshi/Items')) return { Items: [{ Name: '<b>A</b>.mkv', Path: '/m/a.mkv' }], Total: 1 };
        if (path === 'Hoshi/Profiles') return [{ Name: 'cinema', Label: 'cinema', Description: 'd', IsDefault: true }, { Name: 'clear', Label: 'clear', Description: 'd2', IsDefault: false }];
        if (path === 'Hoshi/Status') return { Live: { Stardate: '1.0', Running: false, DryRun: false, Mode: 'run', Percent: 0, Total: 0, Done: 0, Active: [], Log: [] }, Last: null };
        if (path === 'Hoshi/Environment') return { Ffmpeg: 'ffmpeg', Version: 'ffmpeg 6', Found: true, SampleFolder: '/s', MkvPropEdit: opts.noMkv ? null : '/usr/bin/mkvpropedit' };
        if (path === 'Hoshi/Samples') return [];
        return {};
      },
    };
  } });
  const w = dom.window;
  w.document.querySelector('#HoshiPage').dispatchEvent(new w.Event('pageshow'));
  await tick(60);
  const $ = id => w.document.querySelector('#' + id);
  return { w, $, calls, alerts, cfg, dom };
}
const set = (w, el, v) => { if (el.type === 'checkbox') el.checked = v; else el.value = v; el.dispatchEvent(new w.Event(el.tagName === 'SELECT' || el.type === 'checkbox' ? 'change' : 'input', { bubbles: true })); };

(async () => {
  console.log('\n== Dashboard page (real HTML + script, mocked Jellyfin client)');
  let t = await boot({ DefaultAudio: 'original', DisableDefaultSubtitles: true });
  ok('page loads settings: default audio + subtitle option', t.$('sDefAudio').value === 'original' && t.$('sNoSubs').checked);
  ok('forced option enabled while subtitles option is on', t.$('sNoForced').disabled === false);
  ok('loaded form is not "unsaved"', t.$('sSave').textContent === 'Save settings' && t.$('sSaved').textContent === '');
  ok('mkvpropedit hint shows where it was found', t.$('sMkvHint').textContent.includes('/usr/bin/mkvpropedit'));

  t = await boot({}, { noMkv: true });
  ok('mkvpropedit missing: page explains the ffmpeg fallback', t.$('sMkvHint').textContent.includes('Not found') && t.$('sMkvHint').textContent.includes('ffmpeg'));
  ok('forced option disabled while subtitles option is off', t.$('sNoForced').disabled === true);

  // editing marks the form unsaved
  set(t.w, t.$('sDefAudio'), 'stereo21');
  ok('editing shows the unsaved marker and note', t.$('sSave').textContent === 'Save settings *' && /Unsaved/.test(t.$('sSaved').textContent), t.$('sSaved').textContent);
  set(t.w, t.$('sNoSubs'), true);
  ok('turning subtitles option on enables the forced box', t.$('sNoForced').disabled === false);
  set(t.w, t.$('sNoForced'), true);

  // Simulate saves first, then runs, in that order, with the edited values
  t.calls.length = 0;
  t.$('hSim').click(); await tick(80);
  const names = t.calls.map(c => c[0]);
  const iSave = names.indexOf('SAVE'), iRun = names.indexOf('POST Hoshi/Run');
  ok('Simulate: settings saved BEFORE the run starts', iSave >= 0 && iRun > iSave, names.join(' > '));
  const saved = t.calls[iSave][1];
  ok('saved values: 2.1 default, subtitles off, forced off too', saved.DefaultAudio === 'stereo21' && saved.DisableDefaultSubtitles === true && saved.AlsoDisableForcedSubtitles === true, JSON.stringify([saved.DefaultAudio, saved.DisableDefaultSubtitles, saved.AlsoDisableForcedSubtitles]));
  ok('run request is a simulation', t.calls[iRun][1].DryRun === true);
  ok('after the save the marker is gone', t.$('sSave').textContent === 'Save settings' && /Saved/.test(t.$('sSaved').textContent), t.$('sSaved').textContent);

  // nothing changed -> no needless save
  t.calls.length = 0;
  t.$('hRun').click(); await tick(80);
  const n2 = t.calls.map(c => c[0]);
  ok('Run for real with nothing changed: no extra save, run starts', !n2.includes('SAVE') && n2.includes('POST Hoshi/Run') && t.calls.find(c => c[0] === 'POST Hoshi/Run')[1].DryRun === false, n2.join(' > '));

  // Redo uses the same path
  set(t.w, t.$('sDefAudio'), 'original'); set(t.w, t.$('hRedo'), true);
  t.calls.length = 0; t.$('hRun').click(); await tick(80);
  const n3 = t.calls.map(c => c[0]);
  ok('Run with Redo ticked also saves first', n3.indexOf('SAVE') >= 0 && n3.indexOf('SAVE') < n3.indexOf('POST Hoshi/Run') && t.calls.find(c => c[0] === 'POST Hoshi/Run')[1].Redo === true, n3.join(' > '));

  // forced cannot be saved on when the subtitle option is off
  set(t.w, t.$('sNoSubs'), false);
  ok('subtitles option off clears and disables forced', t.$('sNoForced').checked === false && t.$('sNoForced').disabled === true);
  t.calls.length = 0; t.$('sSave').click(); await tick(60);
  const sv = t.calls.find(c => c[0] === 'SAVE')[1];
  ok('explicit Save works and never stores forced=true without subtitles=true', sv.DisableDefaultSubtitles === false && sv.AlsoDisableForcedSubtitles === false);

  // failed save blocks the run
  t = await boot({}, { saveFails: true });
  set(t.w, t.$('sDefAudio'), 'original');
  t.calls.length = 0; t.$('hSim').click(); await tick(80);
  ok('save fails: run NOT started and the admin is told', !t.calls.some(c => c[0] === 'POST Hoshi/Run') && t.alerts.some(a => /could not be saved/.test(a)), JSON.stringify(t.alerts));
  ok('save fails: form stays marked unsaved', t.$('sSave').textContent === 'Save settings *');

  // leaving with unsaved edits asks for confirmation
  const ev = new t.w.Event('beforeunload', { cancelable: true }); t.w.dispatchEvent(ev);
  ok('closing the tab with unsaved edits is intercepted', ev.defaultPrevented === true);
  t = await boot();
  const ev2 = new t.w.Event('beforeunload', { cancelable: true }); t.w.dispatchEvent(ev2);
  ok('closing with nothing unsaved is not intercepted', ev2.defaultPrevented === false);

  t = await boot();
  ok('pick buttons disabled with nothing ticked', t.$('pRun').disabled === true);
  t.$('pFind').click(); await tick(60);
  t.$('pHits').querySelector('input').click();
  ok('ticking enables the buttons; names shown as text', t.$('pRun').disabled === false && t.$('pHits').textContent.includes('<b>A</b>'));
  t.calls.length = 0; t.$('pSim').click(); await tick(80);
  const run = t.calls.find(c => c[0] === 'POST Hoshi/Run');
  ok('Simulate ticked sends only those files', run && run[1].DryRun === true && run[1].Files.join() === '/m/a.mkv');

  console.log(`\n${pass} passed, ${fail} failed`);
  process.exit(fail ? 1 : 0);
})();
