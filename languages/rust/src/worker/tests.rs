use super::{wire::*, *};
use std::io::{self, Read};

struct Fragmented<'a>(&'a [u8]);

impl Read for Fragmented<'_> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let n = 1.min(buf.len());
        self.0.read(&mut buf[..n])
    }
}

#[test]
fn fragmented_frame_stops_at_the_exact_boundary() {
    let limits = Limits::BOOTSTRAP;
    let value = json!({"value":["🌻\0"]});
    let bytes = encode(&value, limits).unwrap();
    let mut frame = vec![];
    write(&mut frame, &bytes).unwrap();
    let mut pipe = Fragmented(&frame);
    assert!(read_bounded(&mut pipe, limits, bytes.len() - 1, 3).is_err());
    assert_eq!(pipe.0, bytes);
    assert!(read_bounded(&mut Fragmented(&frame), limits, bytes.len(), 2).is_err());
    let joined = [frame.as_slice(), frame.as_slice()].concat();
    let mut pipe = Fragmented(&joined);
    assert_eq!(
        read_bounded(&mut pipe, limits, bytes.len(), 3)
            .unwrap()
            .value,
        value
    );
    assert_eq!(pipe.0, frame);
    assert_eq!(read(&mut pipe, limits).unwrap().value, value);
    assert!(pipe.0.is_empty());
}

#[test]
fn rpc_integers_use_the_exact_token_and_leave_the_envelope_strict() {
    for (number, expected) in [
        ("-0", Some(0)),
        ("0e-99999999999", Some(0)),
        ("-40.0e-1", Some(-4)),
        ("0.03E+02", Some(3)),
        ("100000000000000000000.00e-20", Some(1)),
        ("9007199254740991.0", Some(9_007_199_254_740_991)),
        ("-90071992547409910e-1", Some(-9_007_199_254_740_991)),
        ("1.00000000000000001", None),
        ("1e-500", None),
        ("9007199254740990.9", None),
        ("9007199254740992.0", None),
        ("1e100", None),
    ] {
        let raw = format!(r#"{{"na\u006de":{number},"other":"🌻"}}"#);
        let mut frame = vec![];
        write(
            &mut frame,
            format!(r#"{{"type":"host.invoke","sessionGeneration":1.0,"request":{raw}}}"#)
                .as_bytes(),
        )
        .unwrap();
        let message = read(&mut &frame[..], Limits::BOOTSTRAP).unwrap();
        assert_eq!(message.payload_size, raw.len());
        assert_eq!(
            message.value["request"]["name"].as_i64(),
            expected,
            "{number}"
        );
        assert!(integer(&message.value["sessionGeneration"]).is_err());
    }
}

#[test]
fn utc_timestamps_are_canonical() {
    for invalid in [
        "0000-01-01T00:00:00.0000000Z",
        "2000-02-31T12:00:00.0000000Z",
        "2000-01-01T00:00:00.000Z",
        "2000-01-01T00:00:00.0000000+01:00",
    ] {
        assert!(timestamp(&json!(invalid)).is_err());
    }
    timestamp(&json!("9999-12-31T23:59:59.9999999+00:00")).unwrap();
}

#[test]
fn closed_profile_and_exact_utf8_limits() {
    let mut hello = json!({
        "resourceProfile":{
            "version":1,"rpcValueBytes":33554432,"valueDepth":64,"valueNodes":4194304,
            "objectMembers":65536,"inlineDecodedBytes":4194304,"contentReferenceBytes":268435456
        },
        "resourceProfileHash":"193ef7db23f37ba14b8a95a2b3e8f95324c5aae6f2f05313351eb8636a24dc9e"
    });
    let mut limits = Limits::negotiate(&hello).unwrap();
    for bad in [
        json!(0),
        json!(64 << 20 | 1),
        json!(1.0),
        json!(-1),
        json!(null),
    ] {
        hello["resourceProfile"]["rpcValueBytes"] = bad;
        assert!(Limits::negotiate(&hello).is_err());
    }
    hello["resourceProfile"]["rpcValueBytes"] = 33554432.into();
    hello["resourceProfile"]["extra"] = true.into();
    assert!(Limits::negotiate(&hello).is_err());
    limits.value_depth = 2;
    limits.value_nodes = 2;
    limits.object_members = 1;
    limits.rpc_value_bytes = 8;
    for (body, valid) in [
        (r#""\u0061""#, true),
        (r#""\u0061b""#, false),
        (r#""🌻🌻""#, false),
        ("[  true]", true),
        ("[0,1]", false),
        ("[[0]]", false),
    ] {
        let mut raw = vec![];
        write(
            &mut raw,
            format!(r#"{{"type":"host.result","id":"a","value":{body}}}"#).as_bytes(),
        )
        .unwrap();
        assert_eq!(read(&mut &raw[..], limits).is_ok(), valid, "{body}");
    }
    let mut raw = vec![];
    write(
        &mut raw,
        format!(r#"{{"value":0,"x":"{}"}}"#, "x".repeat(RESERVE - 17)).as_bytes(),
    )
    .unwrap();
    assert!(read(&mut &raw[..], limits).is_ok());
    assert!(encode(&json!({"value":0,"x":"x".repeat(RESERVE)}), limits).is_err());
    assert!(encode(&json!({"request":[[1]]}), limits).is_err());
    assert!(parse_json(b"[[0]]", limits).is_err());
    assert!(parse_json(b"[]oops", limits).is_err());
    assert!(parse_json(b"[0]", limits).is_ok());
    assert!(encode(&json!({"value":"\0"}), limits).is_ok());
    assert!(encode(&json!({"value":"\0a"}), limits).is_err());
    limits.inline_decoded_bytes = 2;
    assert_eq!(
        decode_bytes(&encode_bytes(b"ok", limits).unwrap(), limits).unwrap(),
        b"ok"
    );
    for invalid in ["YQ", "YR==", "YWJj", "YQ==\n"] {
        assert!(decode_bytes(&json!(invalid), limits).is_err());
    }
}

#[test]
fn oversized_and_truncated_frames_fail_before_dispatch() {
    for bytes in [
        b"Content-Length: 999999999999\r\n\r\n".as_slice(),
        b"Content-Length: 67174401\r\n\r\n",
        b"Content-Length: 0\r\n\r\n",
        b"Content-Length: 4\r\n\r\n{}",
    ] {
        assert!(read(&mut &bytes[..], Limits::BOOTSTRAP).is_err());
    }
    assert!(hello(&mut &b"Content-Length: 65537\r\n\r\n"[..]).is_err());
    assert!(parse(b"{\"a\":\"\\udfff\"}", 3, 3, 3).is_err());
    let duplicate = json!({"value":{"a":1,"A":2}});
    assert!(encode(&duplicate, Limits::BOOTSTRAP).is_err());
    let deep = format!("{}0{}", "[".repeat(64), "]".repeat(64));
    assert!(parse(deep.as_bytes(), 64, 100, 100).is_err());
    assert!(parse(deep.as_bytes(), 65, 100, 100).is_ok());
}
