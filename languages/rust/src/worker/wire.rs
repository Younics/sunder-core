//! Worker V2 framing. Apply limits before allocation, including when a peer
//! splits one header across many writes. Never include a payload in an error.
use super::{Error, Result, Value, check};
use serde::{
    Deserialize, Serialize,
    de::{DeserializeSeed, Error as _, MapAccess, SeqAccess, Visitor},
};
use serde_json::{Map, value::RawValue};
use sha2::{Digest, Sha256};
use std::{
    collections::{BTreeMap, HashSet},
    fmt,
    io::{self, Read, Write},
};

pub(super) const RESERVE: usize = 64 * 1024;
const MAX_INTEGER: u64 = 9_007_199_254_740_991;

/// Per-item limits chosen by the Host for this process activation.
#[derive(Clone, Copy, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Limits {
    version: u8,
    pub rpc_value_bytes: usize,
    pub value_depth: usize,
    pub value_nodes: usize,
    pub object_members: usize,
    pub inline_decoded_bytes: usize,
    pub content_reference_bytes: usize,
}

impl Limits {
    pub(super) const BOOTSTRAP: Self = Self {
        version: 1,
        rpc_value_bytes: 64 << 20,
        value_depth: 64,
        value_nodes: 8_388_608,
        object_members: 131_072,
        inline_decoded_bytes: 8 << 20,
        content_reference_bytes: 512 << 20,
    };

    pub(super) fn negotiate(hello: &Value) -> Result<Self> {
        let limits: Self = serde_json::from_value(hello["resourceProfile"].clone())
            .map_err(|_| Error::protocol())?;
        let max = Self::BOOTSTRAP;
        check(
            limits.version == 1
                && (1..=max.rpc_value_bytes).contains(&limits.rpc_value_bytes)
                && (1..=max.value_depth).contains(&limits.value_depth)
                && (1..=max.value_nodes).contains(&limits.value_nodes)
                && (1..=max.object_members).contains(&limits.object_members)
                && (1..=max.inline_decoded_bytes).contains(&limits.inline_decoded_bytes)
                && (1..=max.content_reference_bytes).contains(&limits.content_reference_bytes),
        )?;
        // The protocol fixes property order, independently of hello's key order.
        let canonical = serde_json::to_vec(&limits).map_err(|_| Error::protocol())?;
        check(hello["resourceProfileHash"] == sha256(&canonical))?;
        Ok(limits)
    }

    pub(super) fn frame_bytes(self) -> usize {
        self.rpc_value_bytes + RESERVE
    }
}

pub(super) fn sha256(bytes: &[u8]) -> String {
    hex_digest(&Sha256::digest(bytes))
}

pub(super) fn hex_digest(bytes: &[u8]) -> String {
    use std::fmt::Write as _;
    let mut hex = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        write!(hex, "{byte:02x}").expect("writing to a String");
    }
    hex
}

pub(super) fn fields(value: &Value, names: &[&str]) -> Result<()> {
    check(value.as_object().is_some_and(|obj| {
        obj.len() == names.len() && names.iter().all(|key| obj.contains_key(*key))
    }))
}

pub(super) fn text(value: &Value, max: usize) -> Result<&str> {
    value
        .as_str()
        .filter(|s| !s.is_empty() && s.encode_utf16().count() <= max)
        .ok_or_else(Error::protocol)
}

pub(super) fn id(value: &Value) -> Result<&str> {
    let s = text(value, 128)?;
    check(safe_id(s))?;
    Ok(s)
}

pub(super) fn safe_id(s: &str) -> bool {
    !s.is_empty()
        && s.bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_'))
}

pub(super) fn error_code(s: &str) -> bool {
    (1..=128).contains(&s.len())
        && s.bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.'))
}

pub(super) fn integer(value: &Value) -> Result<u64> {
    // serde_json preserves -0 and fractional / exponent tokens as floats.
    value
        .as_u64()
        .filter(|n| *n <= MAX_INTEGER)
        .ok_or_else(Error::protocol)
}

pub(super) fn timestamp(value: &Value) -> Result<time::OffsetDateTime> {
    let s = text(value, 64)?;
    check(
        (s.len() == 28 && s.ends_with('Z') || s.len() == 33 && s.ends_with("+00:00"))
            && s.as_bytes()[10] == b'T'
            && s.as_bytes()[19] == b'.'
            && !s.starts_with("0000")
            && s.as_bytes()[17] < b'6',
    )?;
    time::OffsetDateTime::parse(s, &time::format_description::well_known::Rfc3339)
        .map_err(|_| Error::protocol())
}

// Parsing straight into serde_json::Value would silently overwrite duplicate
// properties. Unicode case folding would also collapse distinct wire names.
struct Strict<'a> {
    depth: usize,
    nodes: &'a mut usize,
    members: usize,
}

impl<'de> DeserializeSeed<'de> for Strict<'_> {
    type Value = Value;
    fn deserialize<D: serde::Deserializer<'de>>(
        self,
        deserializer: D,
    ) -> std::result::Result<Value, D::Error> {
        if self.depth == 0 {
            return Err(D::Error::custom("depth"));
        }
        *self.nodes = self
            .nodes
            .checked_sub(1)
            .ok_or_else(|| D::Error::custom("node limit"))?;
        deserializer.deserialize_any(self)
    }
}

impl<'de> Visitor<'de> for Strict<'_> {
    type Value = Value;
    fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("bounded JSON")
    }
    fn visit_unit<E>(self) -> std::result::Result<Value, E> {
        Ok(Value::Null)
    }
    fn visit_bool<E>(self, b: bool) -> std::result::Result<Value, E> {
        Ok(b.into())
    }
    fn visit_u64<E>(self, n: u64) -> std::result::Result<Value, E> {
        Ok(n.into())
    }
    fn visit_i64<E>(self, n: i64) -> std::result::Result<Value, E> {
        Ok(n.into())
    }
    fn visit_f64<E: serde::de::Error>(self, n: f64) -> std::result::Result<Value, E> {
        if !n.is_finite() {
            return Err(E::custom("non-finite number"));
        }
        Ok(n.into())
    }
    fn visit_str<E>(self, s: &str) -> std::result::Result<Value, E> {
        Ok(s.into())
    }
    fn visit_string<E>(self, s: String) -> std::result::Result<Value, E> {
        Ok(s.into())
    }
    fn visit_map<A: MapAccess<'de>>(self, mut input: A) -> std::result::Result<Value, A::Error> {
        let depth = self
            .depth
            .checked_sub(1)
            .ok_or_else(|| A::Error::custom("depth"))?;
        let mut keys = HashSet::new();
        let mut result = Map::new();
        while let Some(k) = input.next_key::<String>()? {
            if keys.len() == self.members || !keys.insert(k.to_ascii_lowercase()) {
                return Err(A::Error::custom("property"));
            }
            result.insert(
                k,
                input.next_value_seed(Strict {
                    depth,
                    nodes: self.nodes,
                    members: self.members,
                })?,
            );
        }
        Ok(Value::Object(result))
    }
    fn visit_seq<A: SeqAccess<'de>>(self, mut input: A) -> std::result::Result<Value, A::Error> {
        let depth = self
            .depth
            .checked_sub(1)
            .ok_or_else(|| A::Error::custom("depth"))?;
        let mut result = Vec::new();
        while let Some(item) = input.next_element_seed(Strict {
            depth,
            nodes: self.nodes,
            members: self.members,
        })? {
            result.push(item);
        }
        Ok(Value::Array(result))
    }
}

pub(super) fn parse(bytes: &[u8], depth: usize, mut nodes: usize, members: usize) -> Result<Value> {
    let mut decoder = serde_json::Deserializer::from_slice(bytes);
    let value = Strict {
        depth,
        nodes: &mut nodes,
        members,
    }
    .deserialize(&mut decoder)
    .map_err(|_| Error::protocol())?;
    decoder.end().map_err(|_| Error::protocol())?;
    Ok(value)
}

fn payload(root: &Value) -> Option<&Value> {
    root.get("request")
        .or_else(|| root.get("value"))
        .or_else(|| root["error"].get("details"))
}

fn raw_payload<'a>(bytes: &'a [u8], root: &Value) -> Result<&'a str> {
    // Measure the exact encoded representation, including escapes and internal
    // whitespace. Only re-scan the envelope; never clone the RPC value.
    fn raw_fields(bytes: &[u8]) -> Result<BTreeMap<String, &RawValue>> {
        serde_json::from_slice(bytes).map_err(|_| Error::protocol())
    }
    if payload(root).is_none() {
        return Ok("");
    }
    let values = raw_fields(bytes)?;
    if let Some(raw) = values.get("request").or_else(|| values.get("value")) {
        return Ok(raw.get());
    }
    let error = values.get("error").ok_or_else(Error::protocol)?;
    raw_fields(error.get().as_bytes())?
        .get("details")
        .map(|raw| raw.get())
        .ok_or_else(Error::protocol)
}

// RPC integers are mathematical integers. A binary64 conversion alone would
// also accept 1.00000000000000001 and 1e-500. Inspect the validated JSON token
// before making an integer available through Value::as_i64 and the C ABI.
fn exact_integer(raw: &str) -> Option<i64> {
    let unsigned = raw.strip_prefix('-').unwrap_or(raw);
    let (mantissa, exponent) = unsigned.split_once(['e', 'E']).unwrap_or((unsigned, "0"));
    let fraction = mantissa.split_once('.').map_or(0, |(_, f)| f.len());
    let significant = mantissa.trim_end_matches(['0', '.']);
    let trailing = mantissa[significant.len()..]
        .bytes()
        .filter(|&b| b == b'0')
        .count();
    let mut magnitude = 0i64;
    for digit in significant.bytes().filter(|&b| b != b'.') {
        magnitude = magnitude * 10 + i64::from(digit - b'0');
        if magnitude > MAX_INTEGER as i64 {
            return None;
        }
    }
    if magnitude == 0 {
        return Some(0);
    }
    let power = exponent
        .parse::<i64>()
        .ok()?
        .checked_add(trailing as i64 - fraction as i64)?;
    if !(0..=15).contains(&power) {
        return None;
    }
    let value = magnitude.checked_mul(10i64.pow(power as u32))?;
    (value <= MAX_INTEGER as i64).then_some(if raw.starts_with('-') { -value } else { value })
}

fn request_integers(frame: &mut Value, raw: &str) -> Result<()> {
    // Generated methods take a record of scalars. Keep the stricter lexical
    // rules for protocol counters, generations and other envelope fields.
    if frame["type"] == "host.invoke"
        && let Some(fields) = frame.get_mut("request").and_then(Value::as_object_mut)
        && fields.values().any(Value::is_f64)
    {
        let tokens: BTreeMap<String, &RawValue> =
            serde_json::from_str(raw).map_err(|_| Error::protocol())?;
        for (key, field) in fields {
            if field.is_f64()
                && let Some(n) = exact_integer(tokens[key].get())
            {
                *field = n.into();
            }
        }
    }
    Ok(())
}

fn bounds(
    v: &Value,
    depth: usize,
    remaining: &mut usize,
    members: usize,
    check_keys: bool,
) -> Result<()> {
    if depth == 0 || *remaining == 0 {
        return Err(Error::limit());
    }
    *remaining -= 1;
    match v {
        Value::Array(a) => {
            for child in a {
                bounds(child, depth - 1, remaining, members, check_keys)?;
            }
        }
        Value::Object(m) => {
            if m.len() > members {
                return Err(Error::limit());
            }
            let mut keys = HashSet::new();
            for (k, child) in m {
                if check_keys && !keys.insert(k.to_ascii_lowercase()) {
                    return Err(Error::failed());
                }
                bounds(child, depth - 1, remaining, members, check_keys)?;
            }
        }
        _ => {}
    }
    Ok(())
}

fn validate<'a>(bytes: &'a [u8], root: &Value, limits: Limits, outgoing: bool) -> Result<&'a str> {
    let raw = raw_payload(bytes, root)?;
    let size = raw.len();
    if size > limits.rpc_value_bytes || bytes.len() - size > RESERVE {
        return Err(Error::limit());
    }
    if let Some(v) = payload(root) {
        let mut remaining = limits.value_nodes;
        bounds(
            v,
            limits.value_depth,
            &mut remaining,
            limits.object_members,
            outgoing,
        )?;
    }
    Ok(raw)
}

pub(super) struct Message {
    pub value: Value,
    pub payload_size: usize,
}

pub(super) fn read(input: &mut impl Read, limits: Limits) -> Result<Message> {
    read_bounded(input, limits, limits.frame_bytes(), limits.value_depth + 8)
}

pub(super) fn hello(input: &mut impl Read) -> Result<Value> {
    // A hello carries no RPC data. Bound it before allocating a body.
    Ok(read_bounded(input, Limits::BOOTSTRAP, RESERVE, 72)?.value)
}

pub(super) fn read_bounded(
    input: &mut impl Read,
    limits: Limits,
    max_bytes: usize,
    depth: usize,
) -> Result<Message> {
    let mut header = [0; 28]; // canonical header + 8 decimal digits + CRLF CRLF
    let mut len = 0;
    while !header[..len].ends_with(b"\r\n\r\n") {
        check(len < header.len())?;
        input
            .read_exact(&mut header[len..len + 1])
            .map_err(|_| Error::protocol())?;
        len += 1;
    }
    let digits = header[..len - 4]
        .strip_prefix(b"Content-Length: ")
        .ok_or_else(Error::protocol)?;
    check(!digits.is_empty() && digits[0] != b'0' && digits.iter().all(u8::is_ascii_digit))?;
    let count = digits
        .iter()
        .fold(0usize, |n, b| n * 10 + usize::from(b - b'0'));
    check(count <= max_bytes)?;
    let mut bytes = vec![0; count];
    input
        .read_exact(&mut bytes)
        .map_err(|_| Error::protocol())?;
    let mut value = parse(
        &bytes,
        depth,
        limits.value_nodes + RESERVE,
        limits.object_members.max(RESERVE),
    )?;
    check(value.is_object())?;
    let raw = validate(&bytes, &value, limits, false).map_err(|_| Error::protocol())?;
    request_integers(&mut value, raw)?;
    Ok(Message {
        value,
        payload_size: raw.len(),
    })
}

struct Output {
    bytes: Vec<u8>,
    limit: usize,
}

impl Write for Output {
    fn write(&mut self, data: &[u8]) -> io::Result<usize> {
        if data.len() > self.limit - self.bytes.len() {
            return Err(io::ErrorKind::FileTooLarge.into());
        }
        self.bytes.extend_from_slice(data);
        Ok(data.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}

pub(super) fn encode(value: &Value, limits: Limits) -> Result<Vec<u8>> {
    let mut remaining = limits.value_nodes + RESERVE;
    bounds(
        value,
        limits.value_depth + 8,
        &mut remaining,
        limits.object_members.max(RESERVE),
        false,
    )?;
    let mut output = Output {
        bytes: Vec::new(),
        limit: limits.frame_bytes(),
    };
    serde_json::to_writer(&mut output, value).map_err(|_| Error::limit())?;
    validate(&output.bytes, value, limits, true)?;
    Ok(output.bytes)
}

pub(super) fn write(out: &mut impl Write, body: &[u8]) -> io::Result<()> {
    write!(out, "Content-Length: {}\r\n\r\n", body.len())?;
    out.write_all(body)?;
    out.flush()
}
