//! Nokron core — быстрые сетевые замеры, анализ журнала, статистика задержек,
//! нормализация доменов и анонимизация отчётов.

use std::ffi::{CStr, CString};
use std::net::{TcpStream, ToSocketAddrs, UdpSocket};
use std::os::raw::c_char;
use std::time::{Duration, Instant};

// ---------------------------------------------------------------------------
// Сетевые замеры
// ---------------------------------------------------------------------------

/// Разрешает (host, port) в первый SocketAddr.
fn resolve(host: &str, port: u16) -> Option<std::net::SocketAddr> {
    (host, port).to_socket_addrs().ok()?.next()
}

/// TCP-connect замер с DNS-резолвом: миллисекунды или -1.
#[no_mangle]
pub extern "C" fn nokron_measure_tcp(host: *const c_char, port: u16, timeout_ms: u32) -> i64 {
    let host = unsafe { CStr::from_ptr(host) }.to_string_lossy().into_owned();
    let addr = match resolve(&host, port) {
        Some(a) => a,
        None => return -1,
    };
    let start = Instant::now();
    match TcpStream::connect_timeout(&addr, Duration::from_millis(timeout_ms as u64)) {
        Ok(_) => start.elapsed().as_millis() as i64,
        Err(_) => -1,
    }
}

/// STUN-binding UDP-RTT с DNS-резолвом: миллисекунды или -1.
#[no_mangle]
pub extern "C" fn nokron_measure_udp(host: *const c_char, port: u16, timeout_ms: u32) -> i64 {
    let host = unsafe { CStr::from_ptr(host) }.to_string_lossy().into_owned();
    let remote = match resolve(&host, port) {
        Some(a) => a,
        None => return -1,
    };

    let socket = match UdpSocket::bind("0.0.0.0:0") {
        Ok(s) => s,
        Err(_) => return -1,
    };
    if socket.connect(remote).is_err() {
        return -1;
    }
    let _ = socket.set_read_timeout(Some(Duration::from_millis(timeout_ms as u64)));

    let mut req = [0u8; 20];
    req[1] = 0x01;
    req[4..8].copy_from_slice(&0x2112A442u32.to_be_bytes());
    for (i, b) in req[8..20].iter_mut().enumerate() {
        *b = (i as u8).wrapping_mul(7);
    }

    let start = Instant::now();
    if socket.send(&req).is_err() {
        return -1;
    }
    let mut buf = [0u8; 64];
    loop {
        match socket.recv(&mut buf) {
            Ok(n) if n >= 20 => break start.elapsed().as_millis() as i64,
            Ok(_) => continue,
            Err(_) => break -1i64,
        }
    }
}

// ---------------------------------------------------------------------------
// Анализ журнала
// ---------------------------------------------------------------------------

/// Анализ журнала: JSON {total, errors, warnings, first, last}.
#[no_mangle]
pub extern "C" fn nokron_parse_log(path: *const c_char) -> *mut c_char {
    let path = unsafe { CStr::from_ptr(path) }.to_string_lossy().into_owned();
    let content = match std::fs::read_to_string(&path) {
        Ok(c) => c,
        Err(e) => {
            let err = format!(r#"{{"error":"{}"}}"#, json_escape(&e.to_string()));
            return to_cstr(err);
        }
    };

    let mut total = 0u64;
    let mut errors = 0u64;
    let mut warnings = 0u64;
    let mut first_ts: Option<&str> = None;
    let mut last_ts: Option<&str> = None;

    for line in content.lines() {
        let line = line.trim();
        if line.is_empty() {
            continue;
        }
        total += 1;
        let lower = line.to_lowercase();
        if lower.contains("[err") || lower.contains("ошибк") {
            errors += 1;
        } else if lower.contains("[warn") || lower.contains("вниман") || lower.contains("нестабильн") {
            warnings += 1;
        }

        if line.starts_with('[') {
            let end = line.find(']').unwrap_or(0);
            if end >= 3 {
                let ts = &line[1..end];
                if first_ts.is_none() {
                    first_ts = Some(ts);
                }
                last_ts = Some(ts);
            }
        }
    }

    let json = format!(
        r#"{{"total":{},"errors":{},"warnings":{},"first":"{}","last":"{}"}}"#,
        total,
        errors,
        warnings,
        json_escape(first_ts.unwrap_or("")),
        json_escape(last_ts.unwrap_or(""))
    );
    to_cstr(json)
}

// ---------------------------------------------------------------------------
// Статистика задержек
// ---------------------------------------------------------------------------

/// Статистика по замерам задержек (мс). Вход — массив i64 (в C# это long[]).
/// Возвращает JSON: {n, min, max, mean, p50, p95, jitter}.
#[no_mangle]
pub extern "C" fn nokron_latency_stats(samples: *const i64, len: usize) -> *mut c_char {
    if samples.is_null() || len == 0 {
        return to_cstr(r#"{"n":0,"error":"no samples"}"#.to_string());
    }

    let mut v: Vec<i64> = unsafe { std::slice::from_raw_parts(samples, len) }
        .iter()
        .copied()
        .filter(|x| *x >= 0)
        .collect();

    if v.is_empty() {
        return to_cstr(r#"{"n":0,"error":"no valid samples"}"#.to_string());
    }

    v.sort_unstable();

    let n = v.len();
    let min = v[0];
    let max = v[n - 1];
    let mean = v.iter().map(|x| *x as f64).sum::<f64>() / n as f64;
    let p50 = percentile(&v, 50.0);
    let p95 = percentile(&v, 95.0);

    // джиттер = среднее абсолютное отклонение от среднего
    let jitter = v.iter().map(|x| (*x as f64 - mean).abs()).sum::<f64>() / n as f64;

    to_cstr(format!(
        r#"{{"n":{},"min":{},"max":{},"mean":{:.1},"p50":{},"p95":{},"jitter":{:.1}}}"#,
        n, min, max, mean, p50, p95, jitter
    ))
}

fn percentile(sorted: &[i64], p: f64) -> i64 {
    if sorted.is_empty() {
        return 0;
    }
    let idx = ((sorted.len() as f64 - 1.0) * p / 100.0).round() as usize;
    sorted[idx.min(sorted.len() - 1)]
}

// ---------------------------------------------------------------------------
// Нормализация списков доменов
// ---------------------------------------------------------------------------

/// Нормализация и валидация списка доменов (построчно).
/// Возвращает JSON: {total, valid, duplicates, invalid[]}.
#[no_mangle]
pub extern "C" fn nokron_normalize_domains(input: *const c_char) -> *mut c_char {
    let input = cstr_to_string(input);

    let mut total = 0u64;
    let mut valid = 0u64;
    let mut duplicates = 0u64;
    let mut invalid: Vec<String> = Vec::new();
    let mut normalized: Vec<String> = Vec::new();
    let mut seen: std::collections::HashSet<String> = std::collections::HashSet::new();

    for line in input.lines() {
        let t = line.trim();
        if t.is_empty() || t.starts_with('#') {
            continue;
        }
        total += 1;

        // Из строки вида «https://example.com/path?x=1» берём только домен.
        let host = extract_host(t);
        if !is_valid_domain(&host) {
            invalid.push(t.to_string());
            continue;
        }
        valid += 1;
        if !seen.insert(host.clone()) {
            duplicates += 1;
            continue;
        }
        normalized.push(host);
    }

    let inv = invalid
        .iter()
        .map(|s| format!("\"{}\"", json_escape(s)))
        .collect::<Vec<_>>()
        .join(",");
    let norm = normalized
        .iter()
        .map(|s| format!("\"{}\"", json_escape(s)))
        .collect::<Vec<_>>()
        .join(",");

    to_cstr(format!(
        r#"{{"total":{},"valid":{},"duplicates":{},"invalid":[{}],"normalized":[{}]}}"#,
        total, valid, duplicates, inv, norm
    ))
}

/// Достаёт имя хоста из строки: убирает схему, путь, порт, ведущие звёздочки и точки.
fn extract_host(raw: &str) -> String {
    let mut s = raw.trim();

    // схема http:// https:// tcp:// udp://
    if let Some(pos) = s.find("://") {
        s = &s[pos + 3..];
    }
    // учётные данные user:pass@host
    if let Some(pos) = s.rfind('@') {
        s = &s[pos + 1..];
    }
    // путь/параметры/якорь
    if let Some(pos) = s.find(|c| c == '/' || c == '?' || c == '#') {
        s = &s[..pos];
    }
    // порт
    if let Some(pos) = s.rfind(':') {
        let tail = &s[pos + 1..];
        if !tail.is_empty() && tail.chars().all(|c| c.is_ascii_digit()) {
            s = &s[..pos];
        }
    }

    s.trim()
        .trim_start_matches("*.")
        .trim_start_matches('.')
        .trim_end_matches('.')
        .to_lowercase()
}

fn is_valid_domain(d: &str) -> bool {
    if d.is_empty() || d.len() > 253 || !d.contains('.') {
        return false;
    }
    if d.starts_with('.') || d.ends_with('.') || d.contains("..") {
        return false;
    }
    // каждый сегмент: буквы/цифры/дефис, не начинается и не заканчивается дефисом
    d.split('.').all(|seg| {
        !seg.is_empty()
            && seg.len() <= 63
            && !seg.starts_with('-')
            && !seg.ends_with('-')
            && seg.chars().all(|c| c.is_ascii_alphanumeric() || c == '-')
    })
}

// ---------------------------------------------------------------------------
// Анонимизация отчётов
// ---------------------------------------------------------------------------

/// Анонимизация текста: IPv4/IPv6, MAC, пути пользователя, ip:port → SRV_xxxxxx.
#[no_mangle]
pub extern "C" fn nokron_anonymize(input: *const c_char) -> *mut c_char {
    let text = cstr_to_string(input);
    to_cstr(anonymize_text(&text))
}

fn anonymize_text(text: &str) -> String {
    let chars: Vec<char> = text.chars().collect();
    let mut out = String::with_capacity(text.len());
    let mut i = 0;

    while i < chars.len() {
        let c = chars[i];

        // --- путь вида C:\Users\Имя\... ---
        if c.is_ascii_alphabetic()
            && i + 8 < chars.len()
            && chars[i + 1] == ':'
            && (chars[i + 2] == '\\' || chars[i + 2] == '/')
        {
            let head: String = chars[i + 2..(i + 9).min(chars.len())]
                .iter()
                .collect::<String>()
                .to_lowercase();
            if head == "\\users\\" || head == "/users/" {
                // имя пользователя начинается сразу после "<буква>:\Users\"
                let mut j = i + 9;
                while j < chars.len() && chars[j] != '\\' && chars[j] != '/' {
                    j += 1;
                }
                out.push_str("C:\\Users\\[USER]");
                i = j;
                continue;
            }
        }

        // --- MAC-адрес: XX:XX:XX:XX:XX:XX или XX-XX-... (проверять до IPv4) ---
        if c.is_ascii_hexdigit() {
            if let Some(end) = mac_end(&chars, i) {
                out.push_str("[MAC_REDACTED]");
                i = end;
                continue;
            }
        }

        // --- IPv6: серия с "::" либо от 7 двоеточий ---
        if c.is_ascii_hexdigit() || c == ':' {
            let mut j = i;
            while j < chars.len() && (chars[j].is_ascii_hexdigit() || chars[j] == ':' || chars[j] == '.')
            {
                j += 1;
            }
            let run: String = chars[i..j].iter().collect();
            let colons = run.matches(':').count();
            let is_v6 = run.len() >= 3
                && ((colons >= 7) || (run.contains("::") && colons >= 2));
            if is_v6 {
                out.push_str("[IPv6_REDACTED]");
                i = j;
                continue;
            }
        }

        // --- IPv4, возможно с портом ---
        if c.is_ascii_digit() {
            let mut j = i;
            while j < chars.len() && (chars[j].is_ascii_digit() || chars[j] == '.') {
                j += 1;
            }
            let ip_candidate: String = chars[i..j].iter().collect();
            let port = {
                if j + 1 < chars.len() && chars[j] == ':' && chars[j + 1].is_ascii_digit() {
                    let mut k = j + 1;
                    while k < chars.len() && chars[k].is_ascii_digit() {
                        k += 1;
                    }
                    let p: String = chars[j + 1..k].iter().collect();
                    Some((p, k))
                } else {
                    None
                }
            };

            if looks_ipv4(&ip_candidate) {
                match port {
                    Some((p, end)) => {
                        let key = format!("{}:{}", ip_candidate, p);
                        out.push_str(&format!("SRV_{:06X}", hash6(&key)));
                        i = end;
                    }
                    None => {
                        out.push_str("[IP_REDACTED]");
                        i = j;
                    }
                }
                continue;
            }
            out.push_str(&ip_candidate);
            i = j;
            continue;
        }

        out.push(c);
        i += 1;
    }

    out
}

fn looks_ipv4(s: &str) -> bool {
    let parts: Vec<&str> = s.split('.').collect();
    if parts.len() != 4 {
        return false;
    }
    parts.iter().all(|p| {
        !p.is_empty() && p.len() <= 3 && p.chars().all(|c| c.is_ascii_digit())
    })
}

/// Возвращает позицию сразу после MAC-адреса, если он начинается в i.
fn mac_end(chars: &[char], start: usize) -> Option<usize> {
    let sep = if start + 2 < chars.len() {
        chars[start + 2]
    } else {
        return None;
    };
    if sep != ':' && sep != '-' {
        return None;
    }

    let mut i = start;
    for group in 0..6 {
        for _ in 0..2 {
            if i >= chars.len() || !chars[i].is_ascii_hexdigit() {
                return None;
            }
            i += 1;
        }
        if group < 5 {
            if i >= chars.len() || chars[i] != sep {
                return None;
            }
            i += 1;
        }
    }
    Some(i)
}

fn hash6(s: &str) -> u32 {
    let mut h: u32 = 17;
    for b in s.bytes() {
        h = h.wrapping_mul(31).wrapping_add(b as u32);
    }
    h & 0xFFFFFF
}

// ---------------------------------------------------------------------------
// Разбор адреса цели (сайт или host:port)
// ---------------------------------------------------------------------------

/// Разбор адреса: ссылка http(s)://…, host:port или просто домен.
/// Возвращает JSON: {kind:"http"|"tcp", host, port, url} либо {error}.
#[no_mangle]
pub extern "C" fn nokron_parse_target(input: *const c_char) -> *mut c_char {
    let raw = cstr_to_string(input);
    let s = raw.trim().trim_matches(|c| c == '"' || c == '\'').trim();
    if s.is_empty() {
        return to_cstr(r#"{"error":"Пустой адрес"}"#.to_string());
    }

    let lower = s.to_lowercase();
    if lower.starts_with("http://") || lower.starts_with("https://") {
        let https = lower.starts_with("https://");
        let after = &s[s.find("://").unwrap() + 3..];
        let end = after.find(|c| c == '/' || c == '?' || c == '#').unwrap_or(after.len());
        let hostport = &after[..end];
        let (host, mut port) = split_host_port(hostport);
        if host.is_empty() {
            return to_cstr(r#"{"error":"Не удалось определить хост"}"#.to_string());
        }
        if port == 0 {
            port = if https { 443 } else { 80 };
        }
        return to_cstr(format!(
            r#"{{"kind":"http","host":"{}","port":{},"url":"{}"}}"#,
            json_escape(&host),
            port,
            json_escape(s)
        ));
    }

    if let Some((host, port)) = host_port_only(s) {
        return to_cstr(format!(
            r#"{{"kind":"tcp","host":"{}","port":{}}}"#,
            json_escape(&host),
            port
        ));
    }

    if s.contains(' ') || !s.contains('.') {
        return to_cstr(r#"{"error":"Не похоже на адрес сайта или host:port"}"#.to_string());
    }

    to_cstr(format!(
        r#"{{"kind":"http","host":"{}","port":443,"url":"https://{}"}}"#,
        json_escape(s),
        json_escape(s)
    ))
}

/// Делит "host[:port]" на части; порт 0, если его нет или он некорректен.
fn split_host_port(hostport: &str) -> (String, u16) {
    if let Some(pos) = hostport.rfind(':') {
        let tail = &hostport[pos + 1..];
        if !tail.is_empty() && tail.chars().all(|c| c.is_ascii_digit()) {
            if let Ok(p) = tail.parse::<u32>() {
                if (1..=65535).contains(&p) {
                    return (hostport[..pos].to_string(), p as u16);
                }
            }
        }
    }
    (hostport.to_string(), 0)
}

/// Строгий разбор "host:port" (без схемы, путей и пробелов).
fn host_port_only(s: &str) -> Option<(String, u16)> {
    if s.contains('/') || s.contains(' ') {
        return None;
    }
    let pos = s.rfind(':')?;
    let host = &s[..pos];
    let tail = &s[pos + 1..];
    if host.is_empty() || tail.is_empty() || tail.len() > 5 {
        return None;
    }
    if !tail.chars().all(|c| c.is_ascii_digit()) {
        return None;
    }
    let p: u32 = tail.parse().ok()?;
    if !(1..=65535).contains(&p) {
        return None;
    }
    Some((host.to_string(), p as u16))
}

// ---------------------------------------------------------------------------
// Оценка стратегии (0..100)
// ---------------------------------------------------------------------------

/// Оценка стратегии по серии успешных замеров. Вход — массив i64 (мс),
/// число попыток probes и число успехов ok.
/// Возвращает JSON: {successes, availability, speed, stability, total, latency, jitter}.
#[no_mangle]
pub extern "C" fn nokron_score_strategy(
    times: *const i64,
    len: usize,
    probes: u32,
    ok: u32,
) -> *mut c_char {
    let mut v: Vec<i64> = if times.is_null() || len == 0 {
        Vec::new()
    } else {
        unsafe { std::slice::from_raw_parts(times, len) }
            .iter()
            .copied()
            .filter(|x| *x >= 0)
            .collect()
    };

    let availability: i32 = if ok > 0 { 50 } else { 0 };
    let mut latency: i64 = 0;
    let mut jitter: f64 = 0.0;
    let mut speed: i32 = 0;
    let mut stability: i32 = 0;

    if !v.is_empty() {
        v.sort_unstable();
        let mean = v.iter().map(|x| *x as f64).sum::<f64>() / v.len() as f64;
        latency = mean as i64;
        jitter = v
            .iter()
            .map(|x| (*x as f64 - latency as f64).abs())
            .sum::<f64>()
            / v.len() as f64;

        // скорость: 30 баллов при <150 мс, 0 при >600 мс
        let sp = (600i64 - latency) as f64 / 450.0 * 30.0;
        speed = sp.clamp(0.0, 30.0) as i32;

        // стабильность: доля успешных (до 20) минус штраф за джиттер
        let st = ok as f64 / probes.max(1) as f64 * 20.0 - (10.0f64).min(jitter / 15.0);
        stability = st.clamp(0.0, 20.0) as i32;
    }

    let total = availability + speed + stability;
    to_cstr(format!(
        r#"{{"successes":{},"availability":{},"speed":{},"stability":{},"total":{},"latency":{},"jitter":{:.1}}}"#,
        ok, availability, speed, stability, total, latency, jitter
    ))
}

// ---------------------------------------------------------------------------
// Оценка стратегии для игры (жёсткие пороги потерь и джиттера)
// ---------------------------------------------------------------------------

const GAME_MAX_LOSS_PERCENT: f64 = 1.0;
const GAME_MAX_JITTER_MS: f64 = 15.0;

/// Игровая оценка по серии UDP-замеров: потеря пакетов > 1 % — дисквалификация,
/// джиттер > 15 мс — штраф 50 баллов.
#[no_mangle]
pub extern "C" fn nokron_score_game(
    latencies: *const i64,
    len: usize,
    failures: u32,
) -> *mut c_char {
    let mut v: Vec<i64> = if latencies.is_null() || len == 0 {
        Vec::new()
    } else {
        unsafe { std::slice::from_raw_parts(latencies, len) }
            .iter()
            .copied()
            .filter(|x| *x >= 0)
            .collect()
    };

    let sent = v.len() as u64 + failures as u64;
    let received = v.len() as u64;
    let loss = if sent == 0 {
        100.0
    } else {
        failures as f64 * 100.0 / sent as f64
    };

    if v.is_empty() {
        return to_cstr(format!(
            r#"{{"sent":{},"received":0,"loss":100.0,"p50":0,"p95":0,"jitter":0.0,"disqualified":true,"reason":"нет ответов","total":0}}"#,
            sent
        ));
    }

    v.sort_unstable();
    let n = v.len();
    let mean = v.iter().map(|x| *x as f64).sum::<f64>() / n as f64;
    let p50 = v[(((n as f64 * 0.50).ceil() as usize).max(1) - 1).min(n - 1)];
    let p95 = v[(((n as f64 * 0.95).ceil() as usize).max(1) - 1).min(n - 1)];
    let jitter = v.iter().map(|x| (*x as f64 - mean).abs()).sum::<f64>() / n as f64;

    // ЖЁСТКОЕ правило №1: потери выше порога — сразу мимо
    if loss > GAME_MAX_LOSS_PERCENT {
        return to_cstr(format!(
            r#"{{"sent":{},"received":{},"loss":{:.1},"p50":{},"p95":{},"jitter":{:.1},"disqualified":true,"reason":"потери {:.1}% > {}%","total":0}}"#,
            sent, received, loss, p50, p95, jitter, loss, GAME_MAX_LOSS_PERCENT
        ));
    }

    let latency_part = ((200 - p95) as f64 / 200.0 * 70.0).clamp(0.0, 70.0);
    let stability_part = ((GAME_MAX_JITTER_MS - jitter) / GAME_MAX_JITTER_MS * 30.0).clamp(0.0, 30.0);

    // ЖЁСТКОЕ правило №2: большой джиттер — штраф 50 баллов
    let penalty = if jitter > GAME_MAX_JITTER_MS { 50.0 } else { 0.0 };
    let total = (latency_part + stability_part - penalty).clamp(0.0, 100.0) as i32;
    let reason = if penalty > 0.0 {
        format!("джиттер {:.0} мс > {} мс", jitter, GAME_MAX_JITTER_MS)
    } else {
        String::new()
    };

    to_cstr(format!(
        r#"{{"sent":{},"received":{},"loss":{:.1},"p50":{},"p95":{},"jitter":{:.1},"disqualified":false,"reason":"{}","total":{}}}"#,
        sent, received, loss, p50, p95, jitter, json_escape(&reason), total
    ))
}

// ---------------------------------------------------------------------------
// Умная очередь стратегий
// ---------------------------------------------------------------------------

/// Переставляет стратегии: сначала история провайдера, затем пресет, затем
/// «дешёвые» (SIMPLE/FAKE/AUTO) и ALT, в конце остальные.
/// Вход: items — имена через \n; hist_best — лучшая из истории или "";
/// hist_scores — строки "имя\tscore"; preset — имена через \n.
/// Возвращает переставленные имена через \n.
#[no_mangle]
pub extern "C" fn nokron_order_smart(
    items: *const c_char,
    hist_best: *const c_char,
    hist_scores: *const c_char,
    preset: *const c_char,
) -> *mut c_char {
    let items_s = cstr_to_string(items);
    let best = cstr_to_string(hist_best).trim().to_string();
    let scores_s = cstr_to_string(hist_scores);
    let preset_s = cstr_to_string(preset);

    let mut list: Vec<String> = items_s
        .lines()
        .filter(|l| !l.is_empty())
        .map(|s| s.to_string())
        .collect();

    let mut hist: Vec<(String, i64)> = Vec::new();
    for line in scores_s.lines() {
        if line.is_empty() {
            continue;
        }
        if let Some(pos) = line.rfind('\t') {
            let name = &line[..pos];
            let score: i64 = line[pos + 1..].trim().parse().unwrap_or(0);
            hist.push((name.to_string(), score));
        }
    }

    let preset: Vec<String> = preset_s
        .lines()
        .filter(|l| !l.is_empty())
        .map(|s| s.to_string())
        .collect();

    fn take(list: &mut Vec<String>, result: &mut Vec<String>, name: &str) {
        if let Some(pos) = list.iter().position(|x| x == name) {
            let v = list.remove(pos);
            result.push(v);
        }
    }

    let mut result: Vec<String> = Vec::new();

    // 1) накопленная статистика главнее любых догадок
    let history_ready = !best.is_empty() && hist.len() >= 2;
    if history_ready {
        take(&mut list, &mut result, &best);
        hist.sort_by(|a, b| b.1.cmp(&a.1));
        for (name, _) in &hist {
            take(&mut list, &mut result, name);
        }
    } else if !preset.is_empty() {
        // 2) пресет провайдера — стартовая гипотеза, когда истории ещё нет
        for name in &preset {
            take(&mut list, &mut result, name);
        }
    }

    let cheap: Vec<String> = list
        .iter()
        .filter(|s| {
            let u = s.to_uppercase();
            u.contains("SIMPLE") || u.contains("FAKE") || u.contains("AUTO")
        })
        .cloned()
        .collect();
    for name in &cheap {
        take(&mut list, &mut result, name);
    }

    let alt: Vec<String> = list
        .iter()
        .filter(|s| s.to_uppercase().contains("ALT"))
        .cloned()
        .collect();
    for name in &alt {
        take(&mut list, &mut result, name);
    }

    result.extend(list);
    to_cstr(result.join("\n"))
}

// ---------------------------------------------------------------------------
// Прогноз успешности стратегии (эвристика вместо ML)
// ---------------------------------------------------------------------------

/// Возвращает {"score":0..100}. Факты передаются как есть, вся арифметика тут.
#[no_mangle]
pub extern "C" fn nokron_predict(
    strategy: *const c_char,
    best: *const c_char,
    preset_list: *const c_char,
    attempts: u32,
    successes: u32,
    hour: u32,
) -> *mut c_char {
    let strategy = cstr_to_string(strategy);
    let best = cstr_to_string(best);
    let preset_s = cstr_to_string(preset_list);
    let preset: Vec<String> = preset_s
        .lines()
        .filter(|l| !l.is_empty())
        .map(|s| s.to_string())
        .collect();

    let upper = strategy.to_uppercase();
    let is_fake = upper.contains("FAKE");
    let mut score: f64 = 50.0;

    if !best.is_empty() {
        if strategy == best {
            score += 25.0;
        } else if is_fake && best.to_uppercase().contains("FAKE") {
            score += 8.0;
        }
    }

    if !preset.is_empty() {
        if let Some(idx) = preset.iter().position(|p| p == &strategy) {
            score += match idx {
                0 => 15.0,
                1 => 10.0,
                _ => 5.0,
            };
        }
    }

    if attempts >= 3 {
        let rate = successes as f64 / attempts as f64;
        score = score * 0.5 + rate * 100.0 * 0.5;
    }

    // вечером DPI активнее: профили с fake чуть выигрывают
    if (18..=23).contains(&hour) && is_fake {
        score += 4.0;
    }

    let score = score.clamp(0.0, 100.0);
    to_cstr(format!("{{\"score\":{:.2}}}", score))
}

// ---------------------------------------------------------------------------
// Подмена SNI в готовом fake-пакете ClientHello
// ---------------------------------------------------------------------------

/// Читает source, находит расширение server_name и заменяет имя на donor той же
/// длины, пишет в target. Возвращает {"ok":bool,"message":"..."}.
#[no_mangle]
pub extern "C" fn nokron_rewrite_sni(
    source: *const c_char,
    donor: *const c_char,
    target: *const c_char,
) -> *mut c_char {
    let source = cstr_to_string(source);
    let donor = cstr_to_string(donor);
    let target = cstr_to_string(target);

    let data = match std::fs::read(&source) {
        Ok(d) => d,
        Err(_) => return sni_result(false, "исходный fake-пакет не найден"),
    };
    let mut d = data;

    let mut i = 0usize;
    while i + 9 < d.len() {
        // extension_type = server_name (00 00)
        if !(d[i] == 0 && d[i + 1] == 0) {
            i += 1;
            continue;
        }
        let len = ((d[i + 2] as usize) << 8) | (d[i + 3] as usize);
        if len == 0 || i + 4 + len > d.len() {
            i += 1;
            continue;
        }
        if d[i + 4] != 0 {
            i += 1;
            continue;
        }
        let name_len = ((d[i + 5] as usize) << 8) | (d[i + 6] as usize);
        if name_len == 0 || i + 7 + name_len > d.len() {
            i += 1;
            continue;
        }

        let current = String::from_utf8_lossy(&d[i + 7..i + 7 + name_len]).to_string();
        if !current.contains('.') {
            i += 1;
            continue;
        }

        let donor_bytes = donor.as_bytes();
        if donor_bytes.len() > name_len {
            return sni_result(
                false,
                &format!("донор {} длиннее исходного имени ({} байт)", donor, name_len),
            );
        }
        let mut name = donor_bytes.to_vec();
        name.resize(name_len, b'.');
        d[i + 7..i + 7 + name_len].copy_from_slice(&name);

        if std::fs::write(&target, &d).is_err() {
            return sni_result(false, "не удалось записать результат");
        }
        return sni_result(
            true,
            &format!("SNI заменён: {} -> {} ({} байт)", current, donor, name_len),
        );
    }

    sni_result(false, "в файле не найдено поле SNI")
}

fn sni_result(ok: bool, message: &str) -> *mut c_char {
    to_cstr(format!(
        "{{\"ok\":{},\"message\":\"{}\"}}",
        if ok { "true" } else { "false" },
        json_escape(message)
    ))
}

// ---------------------------------------------------------------------------
// Чистка кэша адресов серверов игры
// ---------------------------------------------------------------------------

/// endpoints — адреса через \n; last_seen — строки "адрес\t<unix_ms>".
/// Убирает адреса, не отвечавшие дольше max_age_ms, оставляет свежие и топ по
/// времени ответа, если их больше max_endpoints. Возвращает {"endpoints":[...]}.
#[no_mangle]
pub extern "C" fn nokron_prune_endpoints(
    endpoints: *const c_char,
    last_seen: *const c_char,
    updated_ms: i64,
    now_ms: i64,
    max_age_ms: i64,
    fresh_ms: i64,
    max_endpoints: usize,
) -> *mut c_char {
    let eps_s = cstr_to_string(endpoints);
    let seen_s = cstr_to_string(last_seen);

    let mut eps: Vec<String> = eps_s
        .lines()
        .filter(|l| !l.is_empty())
        .map(|s| s.to_string())
        .collect();

    let mut seen: Vec<(String, i64)> = Vec::new();
    for line in seen_s.lines() {
        if line.is_empty() {
            continue;
        }
        if let Some(pos) = line.rfind('\t') {
            let name = &line[..pos];
            let ms: i64 = line[pos + 1..].trim().parse().unwrap_or(0);
            seen.push((name.to_string(), ms));
        }
    }
    let seen_of = |ep: &str| -> Option<i64> {
        seen.iter()
            .find(|(n, _)| n.eq_ignore_ascii_case(ep))
            .map(|(_, ms)| *ms)
    };

    let fresh = now_ms - updated_ms < fresh_ms;

    // кандидаты на удаление: не отвечали никогда или ответ устарел
    let mut dead: Vec<String> = eps
        .iter()
        .filter(|ep| match seen_of(ep) {
            None => true,
            Some(ms) => now_ms - ms > max_age_ms,
        })
        .cloned()
        .collect();

    // если запись совсем свежая — не выбрасываем ни разу не отвечавшие
    if fresh {
        dead.retain(|ep| seen_of(ep).is_some());
    }

    eps.retain(|ep| !dead.iter().any(|d| d.eq_ignore_ascii_case(ep)));

    if eps.len() > max_endpoints {
        eps.sort_by(|a, b| {
            let am = seen_of(a).unwrap_or(i64::MIN);
            let bm = seen_of(b).unwrap_or(i64::MIN);
            bm.cmp(&am)
        });
        eps.truncate(max_endpoints);
    }

    let arr: Vec<String> = eps
        .iter()
        .map(|e| format!("\"{}\"", json_escape(e)))
        .collect();
    to_cstr(format!("{{\"endpoints\":[{}]}}", arr.join(",")))
}

// ---------------------------------------------------------------------------
// Нормализация одного домена (для редактора списков)
// ---------------------------------------------------------------------------

#[no_mangle]
pub extern "C" fn nokron_normalize_domain(input: *const c_char) -> *mut c_char {
    let raw = cstr_to_string(input);
    // как в C#-редакторе: срезаем кавычки, запятые, точки с запятой по краям
    let cleaned = raw.trim_matches(|c: char| {
        c == '"' || c == '\'' || c == ',' || c == ';' || c.is_whitespace()
    });
    to_cstr(extract_host(cleaned))
}

// ---------------------------------------------------------------------------
// Сетевые проверки цели и разбор HTTP-ответов
// ---------------------------------------------------------------------------

/// Итог проверки в JSON: {"ok":bool,"ms":u64,"error":"..."}
fn probe_result(ok: bool, ms: u64, error: &str) -> *mut c_char {
    to_cstr(format!(
        r#"{{"ok":{},"ms":{},"error":"{}"}}"#,
        ok,
        ms,
        json_escape(error)
    ))
}

fn short_err(s: &str) -> String {
    let mut out: String = s.chars().take(90).collect();
    if s.chars().count() > 90 {
        out.push('…');
    }
    out
}

fn find_subslice(hay: &[u8], needle: &[u8]) -> Option<usize> {
    if needle.is_empty() || hay.len() < needle.len() {
        return None;
    }
    hay.windows(needle.len()).position(|w| w == needle)
}

/// Код статуса из строки "HTTP/1.1 200 OK".
fn parse_status_line(line: &[u8]) -> Option<u16> {
    let text = String::from_utf8_lossy(line);
    let first = text.lines().next()?;
    let mut parts = first.split_whitespace();
    let _proto = parts.next()?;
    parts.next()?.parse::<u16>().ok()
}

/// HTTPS-проверка: TCP + TLS-рукопожатие с SNI хоста, GET /, разбор статуса и тела.
#[no_mangle]
pub extern "C" fn nokron_http_probe(
    host: *const c_char,
    port: u16,
    timeout_ms: u32,
) -> *mut c_char {
    use std::io::{Read, Write};

    let host = cstr_to_string(host);
    let start = Instant::now();
    let addr = match resolve(&host, port) {
        Some(a) => a,
        None => return probe_result(false, 0, "не удалось разрешить имя"),
    };

    let tcp = match TcpStream::connect_timeout(&addr, Duration::from_millis(timeout_ms as u64)) {
        Ok(s) => s,
        Err(_) => return probe_result(false, start.elapsed().as_millis() as u64, "нет соединения"),
    };
    let _ = tcp.set_read_timeout(Some(Duration::from_millis(timeout_ms as u64)));
    let _ = tcp.set_write_timeout(Some(Duration::from_millis(timeout_ms as u64)));

    let connector = match native_tls::TlsConnector::builder().build() {
        Ok(c) => c,
        Err(_) => return probe_result(false, start.elapsed().as_millis() as u64, "TLS недоступен"),
    };
    let mut tls = match connector.connect(&host, tcp) {
        Ok(s) => s,
        Err(e) => {
            return probe_result(false, start.elapsed().as_millis() as u64, &short_err(&e.to_string()))
        }
    };

    let req = format!(
        "GET / HTTP/1.1\r\nHost: {}\r\nUser-Agent: Mozilla/5.0\r\nAccept: */*\r\nConnection: close\r\n\r\n",
        host
    );
    if tls.write_all(req.as_bytes()).is_err() {
        return probe_result(false, start.elapsed().as_millis() as u64, "ошибка отправки");
    }
    let _ = tls.flush();

    let mut buf = vec![0u8; 8192];
    let mut total: Vec<u8> = Vec::new();
    loop {
        match tls.read(&mut buf) {
            Ok(0) => break,
            Ok(n) => {
                total.extend_from_slice(&buf[..n]);
                if total.len() >= 4096 {
                    break;
                }
            }
            Err(_) => break,
        }
    }

    let ms = start.elapsed().as_millis() as u64;
    let status = parse_status_line(&total).unwrap_or(0);
    if status == 0 {
        return probe_result(false, ms, "пустой ответ");
    }
    if status >= 500 {
        return probe_result(false, ms, &format!("HTTP {}", status));
    }
    let has_body = match find_subslice(&total, b"\r\n\r\n") {
        Some(pos) => total.len() > pos + 4,
        None => false,
    };
    let ok = has_body || status == 204;
    probe_result(ok, ms, if ok { "" } else { "пустой ответ" })
}

/// TCP-проверка: только установка соединения.
#[no_mangle]
pub extern "C" fn nokron_tcp_probe(host: *const c_char, port: u16, timeout_ms: u32) -> *mut c_char {
    let host = cstr_to_string(host);
    let start = Instant::now();
    let addr = match resolve(&host, port) {
        Some(a) => a,
        None => return probe_result(false, 0, "не удалось разрешить имя"),
    };
    match TcpStream::connect_timeout(&addr, Duration::from_millis(timeout_ms as u64)) {
        Ok(_) => probe_result(true, start.elapsed().as_millis() as u64, ""),
        Err(_) => probe_result(false, start.elapsed().as_millis() as u64, "нет соединения"),
    }
}

/// Разбор заголовков HTTP-ответа: статус, Server, Content-Type, Location.
#[no_mangle]
pub extern "C" fn nokron_parse_http_headers(head: *const c_char) -> *mut c_char {
    let text = cstr_to_string(head);
    let mut status = 0u16;
    let mut server = String::new();
    let mut content_type = String::new();
    let mut location = String::new();
    for (i, line) in text.split("\r\n").enumerate() {
        if i == 0 {
            status = parse_status_line(line.as_bytes()).unwrap_or(0);
            continue;
        }
        if let Some(pos) = line.find(':') {
            let name = line[..pos].trim().to_lowercase();
            let value = line[pos + 1..].trim().to_string();
            match name.as_str() {
                "server" => server = value,
                "content-type" => content_type = value,
                "location" => location = value,
                _ => {}
            }
        }
    }
    to_cstr(format!(
        r#"{{"status":{},"server":"{}","content_type":"{}","location":"{}"}}"#,
        status,
        json_escape(&server),
        json_escape(&content_type),
        json_escape(&location)
    ))
}

// ---------------------------------------------------------------------------
// Служебное
// ---------------------------------------------------------------------------

fn cstr_to_string(ptr: *const c_char) -> String {
    if ptr.is_null() {
        String::new()
    } else {
        unsafe { CStr::from_ptr(ptr) }.to_string_lossy().into_owned()
    }
}

fn json_escape(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for c in s.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => out.push(' '),
            c => out.push(c),
        }
    }
    out
}

#[no_mangle]
pub extern "C" fn nokron_free_string(ptr: *mut c_char) {
    if ptr.is_null() {
        return;
    }
    unsafe {
        let _ = CString::from_raw(ptr);
    }
}

fn to_cstr(s: String) -> *mut c_char {
    match CString::new(s) {
        Ok(c) => c.into_raw(),
        Err(_) => CString::new("{}").unwrap().into_raw(),
    }
}
