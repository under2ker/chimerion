// Проверки разбора данных в сервере общей карты (аудит CR-21): выдуманные данные, без базы и без сети.
// Запуск: node backend/crowd/test-worker.mjs  (также запускается из общих тестов программы, CrowdScriptTests)
import { isGlobal6, dohUrl, parseSites, pickIncidents, topServers, cleanContact, parseOwnerCommand } from "./worker.js";

let failures = 0;
const check = (cond, what) => { console.log((cond ? "ok   " : "FAIL ") + what); if (!cond) failures++; };
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);

// ---------- isGlobal6: только публичные адреса IPv6 ----------
for (const good of ["2a00:1450::1", "2606:4700:4700::1111", "3fff::1"]) check(isGlobal6(good), `IPv6 ${good} публичный`);
for (const bad of ["::1", "::", "::ffff:8.8.8.8", "fe80::1", "fd00::1", "ff02::1", "0:0:0:0:0:0:0:1", "не адрес", "1.2.3.4"])
  check(!isGlobal6(bad), `IPv6 ${bad} не публичный`);

// ---------- dohUrl: только https, имя хоста, путь без мусора ----------
check(dohUrl("https://dns.google/dns-query") === "https://dns.google/dns-query", "DoH: обычный адрес принят");
check(dohUrl("https://DNS.Example.com/") === "https://dns.example.com/dns-query", "DoH: имя в нижнем регистре, пустой путь → /dns-query");
check(dohUrl("https://dns.example.com:8443/q") === "https://dns.example.com:8443/q", "DoH: порт сохраняется");
check(dohUrl("https://dns.google/q?x=<script>#y") === "https://dns.google/q", "DoH: хвост ?… и #… отрезается");
check(dohUrl("  https://dns.example.com/q  ") === "https://dns.example.com/q", "DoH: пробелы по краям убираются");
for (const bad of ["http://dns.google/dns-query", "https://8.8.8.8/dns-query", "https://user:pw@dns.google/q",
  "https://dns.google/q;x", "https://localhost/q", "ftp://dns.google/", "https://" + "a".repeat(200) + ".com/", 42, null])
  check(dohUrl(bad) === null, `DoH отклонен: ${String(bad).slice(0, 40)}`);

// ---------- parseSites: только известные сайты и булев результат, повторы схлопываются ----------
check(same(parseSites(null), []) && same(parseSites("youtube.com"), []), "сайты: не массив → пусто");
const sites = parseSites([
  { site: " YouTube.com ", ok: true },
  { site: "youtube.com", ok: false },              // повтор: остается последний
  { site: "discord.com", ok: true, bypass: true },
  { site: "discord.com", ok: false },              // без обхода — отдельная запись
  { site: "evil.example", ok: true },              // выдуманный сайт
  { site: "t.me", ok: "yes" },                     // не булев результат
  { site: 5, ok: true },
]);
check(same(sites, [
  { site: "youtube.com", ok: false, bypass: false },
  { site: "discord.com", ok: true, bypass: true },
  { site: "discord.com", ok: false, bypass: false },
]), "сайты: выдуманные и кривые отброшены, повторы схлопнуты");
const many = Array.from({ length: 50 }, (_, i) => ({ site: i < 20 ? "x.com" : "twitch.tv", ok: true }));
check(same(parseSites(many), [{ site: "x.com", ok: true, bypass: false }]), "сайты: берутся только первые 20 записей");

// ---------- pickIncidents: сбой только при свежих жалобах от нескольких людей на обычно рабочий сайт ----------
const row = (o) => ({ site: "youtube.com", bypass: 0, ok6: 1, fail6: 5, maxfail6: 3, senders: 3, okb: 40, failb: 2, since: 1, ...o });
check(pickIncidents([row({})]).length === 1, "сбой: свежие жалобы на обычно рабочий сайт");
check(same(pickIncidents([row({})])[0], { site: "youtube.com", bypass: false, fail: 83, checks: 6, since: 1 }), "сбой: доля и число проверок посчитаны");
check(pickIncidents([row({ ok6: 0, fail6: 3 })]).length === 0, "нет сбоя: мало свежих проверок (3 < 4)");
check(pickIncidents([row({ ok6: 3, fail6: 3 })]).length === 0, "нет сбоя: неудач меньше 60%");
check(pickIncidents([row({ senders: 1 })]).length === 0, "нет сбоя: жалуется один отправитель");
check(pickIncidents([row({ maxfail6: 1 })]).length === 0, "нет сбоя: ни у кого нет двух неудач подряд");
check(pickIncidents([row({ okb: 2, failb: 2 })]).length === 0, "нет сбоя: мало истории (4 < 5)");
check(pickIncidents([row({ okb: 3, failb: 3 })]).length === 0, "нет сбоя: сайт и раньше работал плохо (<70%)");
const order = pickIncidents([row({ site: "x.com" }), row({ site: "twitch.tv", ok6: 2, fail6: 10 })]).map((i) => i.site);
check(same(order, ["twitch.tv", "x.com"]), "сбои: сначала с большим числом проверок");

// ---------- topServers: лучшие по доле успешных, мало данных — не в списке ----------
const top = topServers([
  { server: "a", name: "A", service: "chatgpt", ok6: 9, fail6: 1 },
  { server: "a", name: "A", service: "claude", ok6: 10, fail6: 0 },
  { server: "b", service: "chatgpt", ok6: 20, fail6: 0 },
  { server: "c", name: "C", service: "chatgpt", ok6: 5, fail6: 0 },   // мало проверок
  { server: "d", name: "D", service: "chatgpt", ok6: 10, fail6: 10 },
]);
check(same(top.map((t) => t.server), ["b", "a", "d"]), "лучшие: по доле успехов, сервер с 5 проверками отброшен");
check(top[0].name === "b" && top[0].rate === 100, "лучшие: без имени показывается адрес");
check(same(top[1].services, { chatgpt: 90, claude: 100 }) && top[1].rate === 95, "лучшие: доли по сервисам и общая");
check(topServers([{ server: "e", service: "x", ok6: 10, fail6: 0 }, { server: "f", service: "x", ok6: 20, fail6: 0 }])[0].server === "f",
  "лучшие: при равной доле выше тот, у кого больше проверок");
check(topServers(Array.from({ length: 9 }, (_, i) => ({ server: "s" + i, service: "x", ok6: 10, fail6: 0 }))).length === 5,
  "лучшие: не больше пяти");

// ---------- cleanContact: контакт для ответа на обращение ----------
check(same(cleanContact({ kind: "email", value: " me@example.com " }), { kind: "email", value: "me@example.com" }), "контакт: почта");
check(same(cleanContact({ kind: "tg", value: "durov_test" }), { kind: "tg", value: "@durov_test" }), "контакт: имя Telegram получает @");
check(same(cleanContact({ kind: "tgid", value: "123456789" }), { kind: "tgid", value: "123456789" }), "контакт: номер Telegram");
for (const bad of [null, {}, { kind: "email", value: "не почта" }, { kind: "email", value: "<a@b.cc>" }, { kind: "tg", value: "@abc" },
  { kind: "tg", value: "1abcdef" }, { kind: "tgid", value: "12" }, { kind: "phone", value: "+79990000000" }, { kind: "email", value: 5 }])
  check(cleanContact(bad) === null, `контакт отклонен: ${JSON.stringify(bad)}`);

// ---------- parseOwnerCommand: команды владельца в боте обращений ----------
check(same(parseOwnerCommand("/tickets"), { cmd: "list" }), "команда: список обращений");
check(same(parseOwnerCommand("/t 12"), { cmd: "show", id: 12 }), "команда: показать обращение");
check(same(parseOwnerCommand("/reply 12 Спасибо,\nисправлено"), { cmd: "reply", id: 12, version: null, text: "Спасибо,\nисправлено" }), "команда: ответ в несколько строк");
check(parseOwnerCommand("/reply 12") === null, "команда: ответ без текста отклонен");
check(same(parseOwnerCommand("/fixed 7 0.1.201 Обновитесь"), { cmd: "fixed", id: 7, version: "0.1.201", text: "Обновитесь" }), "команда: исправлено в версии с текстом");
check(same(parseOwnerCommand("/fixed 7"), { cmd: "fixed", id: 7, version: null, text: null }), "команда: исправлено без версии");
check(same(parseOwnerCommand("/close@ChimerionBot 3"), { cmd: "close", id: 3, version: null, text: null }), "команда: с именем бота");
check(same(parseOwnerCommand("/WORK 5"), { cmd: "work", id: 5, version: null, text: null }), "команда: регистр не важен");
for (const bad of ["", null, "привет", "/delete 5", "/close", "/t", "/close 1234567890"])
  check(parseOwnerCommand(bad) === null, `команда отклонена: ${JSON.stringify(bad)}`);

console.log(failures ? `FAILED: ${failures}` : "all ok");
process.exit(failures ? 1 : 0);
