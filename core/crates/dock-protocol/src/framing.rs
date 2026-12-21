use std::io::{Read, Write};

use crate::{Envelope, MAX_JSON_DEPTH, PROTOCOL_VERSION, ProtocolError};

/// Check JSON nesting depth before deserializing to prevent stack exhaustion.
pub fn validate_json_depth(bytes: &[u8], max_depth: usize) -> Result<(), ProtocolError> {
    let mut depth: usize = 0;
    let mut in_string = false;
    let mut escaped = false;

    for &b in bytes {
        if in_string {
            if escaped {
                escaped = false;
            } else if b == b'\\' {
                escaped = true;
            } else if b == b'"' {
                in_string = false;
            }
            continue;
        }
        match b {
            b'"' => in_string = true,
            b'{' | b'[' => {
                depth += 1;
                if depth > max_depth {
                    return Err(ProtocolError::JsonTooDeep { max: max_depth });
                }
            }
            b'}' | b']' => {
                depth = depth.saturating_sub(1);
            }
            _ => {}
        }
    }
    Ok(())
}

/// Encode an Envelope into a 4-byte little-endian length-prefixed UTF-8 JSON frame.
pub fn encode_frame(envelope: &Envelope, max_frame_bytes: usize) -> Result<Vec<u8>, ProtocolError> {
    let payload = serde_json::to_vec(envelope)?;
    if payload.is_empty() {
        return Err(ProtocolError::EmptyFrame);
    }
    if payload.len() > max_frame_bytes {
        return Err(ProtocolError::FrameTooLarge {
            len: payload.len(),
            max: max_frame_bytes,
        });
    }
    let len_u32 = u32::try_from(payload.len()).map_err(|_| ProtocolError::FrameTooLarge {
        len: payload.len(),
        max: max_frame_bytes,
    })?;
    let mut out = Vec::with_capacity(4 + payload.len());
    out.extend_from_slice(&len_u32.to_le_bytes());
    out.extend_from_slice(&payload);
    Ok(out)
}

/// Validate a raw payload slice (without the 4-byte prefix) and deserialize into an Envelope.
pub fn decode_payload(payload: &[u8], max_frame_bytes: usize) -> Result<Envelope, ProtocolError> {
    if payload.is_empty() {
        return Err(ProtocolError::EmptyFrame);
    }
    if payload.len() > max_frame_bytes {
        return Err(ProtocolError::FrameTooLarge {
            len: payload.len(),
            max: max_frame_bytes,
        });
    }
    let text = std::str::from_utf8(payload).map_err(|_| ProtocolError::InvalidUtf8)?;
    validate_json_depth(text.as_bytes(), MAX_JSON_DEPTH)?;
    let env: Envelope = serde_json::from_str(text)?;
    if env.v != PROTOCOL_VERSION {
        return Err(ProtocolError::UnsupportedVersion {
            got: env.v,
            expected: PROTOCOL_VERSION,
        });
    }
    Ok(env)
}

/// Validate frame length header before allocating memory.
pub fn parse_frame_len(header: [u8; 4], max_frame_bytes: usize) -> Result<usize, ProtocolError> {
    let len = u32::from_le_bytes(header) as usize;
    if len == 0 {
        return Err(ProtocolError::EmptyFrame);
    }
    if len > max_frame_bytes {
        return Err(ProtocolError::FrameTooLarge {
            len,
            max: max_frame_bytes,
        });
    }
    Ok(len)
}

/// Synchronously write a length-prefixed frame.
pub fn write_frame_sync<W: Write>(
    writer: &mut W,
    envelope: &Envelope,
    max_frame_bytes: usize,
) -> Result<(), ProtocolError> {
    let frame = encode_frame(envelope, max_frame_bytes)?;
    writer.write_all(&frame)?;
    writer.flush()?;
    Ok(())
}

/// Synchronously read a length-prefixed frame with strict length validation before allocation.
pub fn read_frame_sync<R: Read>(
    reader: &mut R,
    max_frame_bytes: usize,
) -> Result<Envelope, ProtocolError> {
    let mut header = [0u8; 4];
    reader.read_exact(&mut header)?;
    let len = parse_frame_len(header, max_frame_bytes)?;
    let mut buf = vec![0u8; len];
    reader.read_exact(&mut buf)?;
    decode_payload(&buf, max_frame_bytes)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{ErrorCode, MessageBody, PingPayload};
    use std::io::Cursor;

    #[test]
    fn roundtrip_envelope_and_partial_reads() {
        let env = Envelope::with_id("msg-1", MessageBody::Ping(PingPayload { tick_ms: 42 }));
        let frame = encode_frame(&env, 4096).unwrap();

        struct OneByteReader {
            data: Vec<u8>,
            pos: usize,
        }
        impl Read for OneByteReader {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                if self.pos >= self.data.len() || buf.is_empty() {
                    return Ok(0);
                }
                buf[0] = self.data[self.pos];
                self.pos += 1;
                Ok(1)
            }
        }

        let mut reader = OneByteReader {
            data: frame,
            pos: 0,
        };
        let decoded = read_frame_sync(&mut reader, 4096).unwrap();
        assert_eq!(decoded, env);
    }

    #[test]
    fn rejects_oversized_length_before_allocation() {
        let huge = (u32::MAX).to_le_bytes();
        let err = parse_frame_len(huge, 256 * 1024).unwrap_err();
        assert_eq!(err.code(), ErrorCode::InvalidFrame);
    }

    #[test]
    fn rejects_invalid_utf8() {
        let bad = [0xff, 0xfe, 0xfd];
        let err = decode_payload(&bad, 1024).unwrap_err();
        assert_eq!(err.code(), ErrorCode::InvalidFrame);
    }

    #[test]
    fn rejects_excessive_json_depth() {
        let mut s = String::new();
        for _ in 0..40 {
            s.push('[');
        }
        for _ in 0..40 {
            s.push(']');
        }
        let err = validate_json_depth(s.as_bytes(), MAX_JSON_DEPTH).unwrap_err();
        assert_eq!(err.code(), ErrorCode::InvalidPayload);
    }

    #[test]
    fn rejects_unsupported_version() {
        let raw = br#"{"v":2,"type":"ping","message_id":"m1","payload":{"tick_ms":1}}"#;
        let err = decode_payload(raw, 4096).unwrap_err();
        assert_eq!(err.code(), ErrorCode::UnsupportedVersion);
    }

    #[test]
    fn rejects_empty_frame() {
        let mut cur = Cursor::new(0u32.to_le_bytes());
        let err = read_frame_sync(&mut cur, 1024).unwrap_err();
        assert_eq!(err.code(), ErrorCode::InvalidFrame);
    }
}
