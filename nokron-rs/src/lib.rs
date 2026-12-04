//! Nokron core — быстрые сетевые замеры и анализ журнала на Rust.

use std::ffi::{CStr, CString};
use std::net::{TcpStream, ToSocketAddrs, UdpSocket};
use std::os::raw::c_char;
use std::time::{Duration, Instant};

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

/// Анализ журнала: JSON {total, errors, warnings, first, last}.
#[no_mangle]
pub extern "C" fn nokron_parse_log(path: *const c_char) -> *mut c_char {
    let path = unsafe { CStr::from_ptr(path) }.to_string_lossy().into_owned();
    let content = match std::fs::read_to_string(&path) {
        Ok(c) => c,
        Err(e) => {
            let err = format!(r#"{{"error":"{}"}}"#, e.to_string().replace('"', "\\\""));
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
        first_ts.unwrap_or(""),
        last_ts.unwrap_or("")
    );
    to_cstr(json)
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
