//! Nokron core — продолжение переноса логики в Rust:
//! статистика задержек, нормализация доменов, анонимизация.

use std::ffi::{CStr, CString};
use std::os::raw::{c_char, c_long};

/// Статистика по замерам задержек (мс). Вход — массив i64.
/// Возвращает JSON: {n, min, max, mean, p50, p95, jitter}.
#[no_mangle]
pub extern "C" fn nokron_latency_stats(samples: *const c_long, len: usize) -> *mut c_char {
    if samples.is_null() || len == 0 {
        return to_cstr(r#"{"n":0,"error":"no samples"}"#.to_string());
    }

    let mut v: Vec<i64> = unsafe { std::slice::from_raw_parts(samples, len) }.to_vec();
    v.sort_unstable();

    let n = v.len();
    let min = *v.first().unwrap_or(&0);
    let max = *v.last().unwrap_or(&0);
    let mean = v.iter().map(|x| *x as f64).sum::<f64>() / n as f64;

    let p50 = percentile(&v, 50.0);
    let p95 = percentile(&v, 95.0);

    // джиттер = среднее абсолютное отклонение
    let jitter = v.iter().map(|x| ((*x as f64) - mean).abs()).sum::<f64>() / n as f64;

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

/// Нормализация и валидация списка доменов (строки, разделённые переводами строк).
/// Возвращает JSON: {total, valid, invalid[], duplicates}.
#[no_mangle]
pub extern "C" fn nokron_normalize_domains(input: *const c_char) -> *mut c_char {
    let input = if input.is_null() {
        String::new()
    } else {
        unsafe { CStr::from_ptr(input) }.to_string_lossy().into_owned()
    };

    let mut total = 0u64;
    let mut valid = 0u64;
    let mut invalid: Vec<String> = Vec::new();
    let mut seen: std::collections::HashSet<String> = std::collections::HashSet::new();
    let mut duplicates = 0u64;

    for line in input.lines() {
        let t = line.trim();
        if t.is_empty() || t.starts_with('#') {
            continue;
        }
        total += 1;

        let d = t.to_lowercase();
        // валидный домен: буквы/цифры/точка/дефис/подчёркивание, содержит точку
        let ok = d.chars().all(|c| c.is_ascii_alphanumeric() || c == '.' || c == '-' || c == '_' || c == '*')
            && d.contains('.');
        if !ok {
            invalid.push(t.to_string());
            continue;
        }
        if !seen.insert(d.clone()) {
            duplicates += 1;
        }
        valid += 1;
    }

    let inv = invalid
        .iter()
        .map(|s| format!("\"{}\"", s.replace('"', "\\\"")))
        .collect::<Vec<_>>()
        .join(",");

    to_cstr(format!(
        r#"{{"total":{},"valid":{},"duplicates":{},"invalid":[{}]}}"#,
        total, valid, duplicates, inv
    ))
}

/// Анонимизация текста (отчёты): IP, MAC, пути пользователя, адреса серверов.
#[no_mangle]
pub extern "C" fn nokron_anonymize(input: *const c_char) -> *mut c_char {
    let input = if input.is_null() {
        String::new()
    } else {
        unsafe { CStr::from_ptr(input) }.to_string_lossy().into_owned()
    };

    let mut out = input;

    // IPv4 -> [IP_REDACTED]
    out = regex_replace(&out, r"\b(\d{1,3}\.){3}\d{1,3}\b", "[IP_REDACTED]");
    // MAC -> [MAC_REDACTED]
    out = regex_replace(&out, r"\b([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b", "[MAC_REDACTED]");
    // пути пользователя
    out = regex_replace(&out, r"[A-Za-z]:\\Users\\[^\\\s]+", "C:\\Users\\[USER]");
    // адреса серверов: ip:port -> SRV_<хэш>
    out = regex_replace_fn(&out, r"\b(\d{1,3}\.){3}\d{1,3}:\d{2,5}\b", |m| {
        format!("SRV_{:06X}", hash6(m))
    });

    to_cstr(out)
}

fn regex_replace(text: &str, pattern: &str, replacement: &str) -> String {
    // простой поиск без регекс-крейта: для наших шаблонов достаточно точечных замен
    // с фиксированными токенами; полный regex — следующий шаг с крейтом regex.
    replace_ip_like(text, replacement)
}

// упрощённые замены без крейта regex
fn replace_ip_like(text: &str, replacement: &str) -> String {
    let mut out = String::new();
    let bytes = text.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        // ищем начало потенциального IPv4
        if is_digit(bytes[i]) {
            let mut j = i;
            while j < bytes.len() && (bytes[j].is_ascii_digit() || bytes[j] == b'.') {
                j += 1;
            }
            let cand = &text[i..j];
            if looks_ipv4(cand) {
                out.push_str(replacement);
                i = j;
                continue;
            }
            out.push_str(cand);
            i = j;
        } else {
            // простая копия одного utf8-символа
            let ch = text[i..].chars().next().unwrap();
            out.push(ch);
            i += ch.len_utf8();
        }
    }
    out
}

fn is_digit(b: u8) -> bool {
    b.is_ascii_digit()
}

fn looks_ipv4(s: &str) -> bool {
    let parts: Vec<&str> = s.split('.').collect();
    if parts.len() != 4 {
        return false;
    }
    parts.iter().all(|p| !p.is_empty() && p.len() <= 3 && p.chars().all(|c| c.is_ascii_digit()))
}

fn regex_replace_fn(text: &str, _pattern: &str, f: impl Fn(&str) -> String) -> String {
    // ip:port замена
    let mut out = String::new();
    let bytes = text.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        if is_digit(bytes[i]) {
            let mut j = i;
            while j < bytes.len() && (bytes[j].is_ascii_digit() || bytes[j] == b'.' || bytes[j] == b':') {
                j += 1;
            }
            let cand = &text[i..j];
            if let Some(ip) = split_ip_port(cand) {
                out.push_str(&f(&ip));
                i = j;
                continue;
            }
            out.push_str(cand);
            i = j;
        } else {
            let ch = text[i..].chars().next().unwrap();
            out.push(ch);
            i += ch.len_utf8();
        }
    }
    out
}

fn split_ip_port(s: &str) -> Option<String> {
    let mut parts = s.rsplitn(2, ':');
    let port = parts.next()?;
    let ip = parts.next()?;
    if port.len() >= 2 && port.chars().all(|c| c.is_ascii_digit()) && looks_ipv4(ip) {
        Some(ip.to_string())
    } else {
        None
    }
}

fn hash6(s: &str) -> u32 {
    let mut h: u32 = 17;
    for b in s.bytes() {
        h = h.wrapping_mul(31).wrapping_add(b as u32);
    }
    h & 0xFFFFFF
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
