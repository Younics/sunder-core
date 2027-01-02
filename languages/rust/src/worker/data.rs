//! All durable storage goes through the Host. Payload files are single-use
//! transport buffers in the activation's temporary directory.
use super::{Context, Error, Package, Result, Value, check, client::reserve, json, wire::*};
use std::{
    fs::{File, OpenOptions},
    io::{Read, Write},
    path::{Path, PathBuf},
};

const INLINE: usize = 64 * 1024;
const DATA: usize = 1024 * 1024;
const FILE: usize = 16 * DATA;

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Store {
    State,
    Settings,
    Secrets,
}

fn valid_key(key: &str) -> bool {
    (1..=256).contains(&key.len())
        && key
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'-' | b'_'))
}

fn file_path(s: &str) -> Result<()> {
    if s.len() > 1024
        || s.bytes()
            .any(|b| !(32..=126).contains(&b) || b"\\<>:\"|?*".contains(&b))
    {
        return Err(Error::failed());
    }
    for part in s.split('/') {
        let name = part
            .split('.')
            .next()
            .unwrap_or_default()
            .to_ascii_uppercase();
        if !(1..=255).contains(&part.len())
            || part.ends_with(['.', ' '])
            || matches!(name.as_str(), "CON" | "PRN" | "AUX" | "NUL")
            || matches!(
                name.as_bytes(),
                [b'C', b'O', b'M', b'1'..=b'9'] | [b'L', b'P', b'T', b'1'..=b'9']
            )
        {
            return Err(Error::failed());
        }
    }
    Ok(())
}

impl Context {
    pub(super) fn host_file(&self, directory: &str, file: &Value) -> Result<PathBuf> {
        let root = self.temporary_root().join(directory);
        let path = Path::new(text(file, 4096)?);
        check(path.is_absolute() && !root.is_symlink() && !path.is_symlink() && path.is_file())?;
        let physical = path.canonicalize().map_err(|_| Error::protocol())?;
        check(physical.parent() == Some(root.as_path()))?;
        Ok(physical)
    }

    fn download(&self, value: &Value, maximum: usize) -> Result<Vec<u8>> {
        fields(value, &["kind", "handleId", "length", "filePath", "sha256"])?;
        let handle = id(&value["handleId"])?;
        let _identity = self.claim("payload", handle)?;
        let result = (|| {
            self.check_cancelled()?;
            let size = integer(&value["length"])?;
            check(value["kind"] == "payload" && size <= maximum as u64)?;
            let path = self.host_file("payload", &value["filePath"])?;
            let mut data = Vec::new();
            File::open(path)
                .and_then(|f| f.take(size + 1).read_to_end(&mut data))
                .map_err(|_| Error::protocol())?;
            check(
                data.len() as u64 == size
                    && text(&value["sha256"], 64)?.eq_ignore_ascii_case(&sha256(&data)),
            )?;
            Ok(data)
        })();
        self.cleanup("worker.payload-release", json!({"handleId":handle}))?;
        result
    }

    fn upload(&self, bytes: &[u8], op: &'static str, mut args: Value, field: &str) -> Result<()> {
        let _slot = reserve(&self.resources.payloads, 16)?;
        let allocation = self.request("worker.payload-allocate", json!({"length":bytes.len()}))?;
        let handle = self.received(id(&allocation["handleId"]))?;
        let _identity = self.claim("payload", handle)?;
        let mut submitted = false;
        let result = (|| {
            fields(&allocation, &["handleId", "filePath", "length"])?;
            check(integer(&allocation["length"])? == bytes.len() as u64)?;
            let path = self.host_file("payload", &allocation["filePath"])?;
            self.check_cancelled()?;
            {
                let mut file = OpenOptions::new()
                    .write(true)
                    .truncate(true)
                    .open(path)
                    .map_err(|_| Error::protocol())?;
                file.write_all(bytes)
                    .and_then(|_| file.flush())
                    .map_err(|_| Error::protocol())?;
            }
            args[field] = json!({"kind":"payload","handleId":handle,"length":bytes.len(),"sha256":sha256(bytes)});
            check(self.exchange(op, args, None, &mut submitted)?.is_null())
        })();
        // Once the mutation was queued the Host owns the upload, including on
        // cancellation or refusal. A second release is a protocol violation.
        if !submitted {
            self.cleanup("worker.payload-release", json!({"handleId":handle}))?;
        }
        self.received(result)
    }

    pub fn get(&self, store: Store, key: &str) -> Result<Option<String>> {
        self.get_data(store, key, false)
    }

    pub fn stored_setting(&self, key: &str) -> Result<Option<String>> {
        self.get_data(Store::Settings, key, true)
    }

    pub fn contains_state(&self, key: &str) -> Result<bool> {
        if !valid_key(key) {
            return Err(Error::failed());
        }
        let value = self.request("worker.state-get", json!({"key":key,"mode":"contains"}))?;
        self.received(value.as_bool().ok_or_else(Error::protocol))
    }

    fn get_data(&self, store: Store, key: &str, stored: bool) -> Result<Option<String>> {
        if !valid_key(key) {
            return Err(Error::failed());
        }
        let _slot = reserve(&self.resources.payloads, 16)?;
        let value = match store {
            Store::State => self.request("worker.state-get", json!({"key":key,"mode":"value"}))?,
            Store::Settings => self.request(
                "worker.settings-get",
                json!({"key":key,"mode":if stored {"stored"} else {"effective"}}),
            )?,
            Store::Secrets => self.request("worker.secrets-get", json!({"key":key}))?,
        };
        self.received((|| {
            if value["kind"] == "inline" {
                fields(&value, &["kind", "value"])?;
                if value["value"].is_null() {
                    return Ok(None);
                }
                let s = value["value"].as_str().ok_or_else(Error::protocol)?;
                check(s.len() <= INLINE)?;
                return Ok(Some(s.to_owned()));
            }
            String::from_utf8(self.download(&value, DATA)?)
                .map(Some)
                .map_err(|_| Error::protocol())
        })())
    }

    pub fn set(&self, store: Store, key: &str, value: &str) -> Result<()> {
        if !valid_key(key) || value.len() > DATA {
            return Err(Error::failed());
        }
        let op = match store {
            Store::State => "worker.state-set",
            Store::Settings => "worker.settings-set",
            Store::Secrets => "worker.secrets-set",
        };
        if value.len() <= INLINE {
            return self.unit(
                op,
                json!({"key":key,"value":{"kind":"inline","value":value}}),
            );
        }
        self.upload(value.as_bytes(), op, json!({"key":key}), "value")
    }

    pub fn delete(&self, store: Store, key: &str) -> Result<()> {
        if !valid_key(key) {
            return Err(Error::failed());
        }
        self.unit(
            match store {
                Store::State => "worker.state-delete",
                Store::Settings => "worker.settings-delete",
                Store::Secrets => "worker.secrets-delete",
            },
            json!({"key":key}),
        )
    }

    pub fn state_keys(&self, prefix: Option<&str>) -> Result<Vec<String>> {
        if prefix.is_some_and(|s| !valid_key(s)) {
            return Err(Error::failed());
        }
        let _slot = reserve(&self.resources.payloads, 16)?;
        let mut value = self.request("worker.state-list", json!({"prefix":prefix}))?;
        self.received((|| {
            let keys = if value["kind"] == "inline" {
                fields(&value, &["kind", "keys"])?;
                check(
                    serde_json::to_vec(&value["keys"])
                        .map_err(|_| Error::protocol())?
                        .len()
                        <= INLINE,
                )?;
                value["keys"].take()
            } else {
                parse(&self.download(&value, DATA)?, 2, DATA, 1)?
            };
            let keys: Vec<String> = serde_json::from_value(keys).map_err(|_| Error::protocol())?;
            check(
                keys.windows(2).all(|pair| pair[0] < pair[1])
                    && keys
                        .iter()
                        .all(|s| valid_key(s) && prefix.is_none_or(|p| s.starts_with(p))),
            )?;
            Ok(keys)
        })())
    }

    pub fn read_file(&self, path: &str) -> Result<Option<Vec<u8>>> {
        file_path(path)?;
        let _slot = reserve(&self.resources.payloads, 16)?;
        let result = self.request("worker.files-read", json!({"relativePath":path}))?;
        if result.is_null() {
            return Ok(None);
        }
        self.received(self.download(&result, FILE)).map(Some)
    }

    pub fn write_file(&self, path: &str, bytes: &[u8]) -> Result<()> {
        file_path(path)?;
        if bytes.len() > FILE {
            return Err(Error::limit());
        }
        self.upload(
            bytes,
            "worker.files-write",
            json!({"relativePath":path}),
            "contents",
        )
    }

    pub fn delete_file(&self, path: &str) -> Result<()> {
        file_path(path)?;
        self.unit("worker.files-delete", json!({"relativePath":path}))
    }

    pub(super) fn apply_migrations(&self, package: &dyn Package) -> Result<()> {
        for plan in &self.activation.config.storage_migrations {
            let store = text(&plan["store"], 16)?;
            let mut rules = plan["rules"].as_array().ok_or_else(Error::failed)?.clone();
            let dynamic = rules
                .iter()
                .filter(|r| r["kind"] == "dynamic-cleanup")
                .count();
            check(rules.len() <= 32)?;
            if dynamic > 0 {
                let snapshot = self.request("worker.migration-keys", json!({"store":store}))?;
                fields(&snapshot, &["keys"])?;
                let keys = snapshot["keys"].as_array().ok_or_else(Error::protocol)?;
                check(keys.len() <= 2048 && keys.len() * dynamic <= 4096)?;
                let mut previous: Option<&str> = None;
                for key in keys {
                    let current = text(key, 4096)?;
                    check(
                        previous.is_none_or(|prev| prev.encode_utf16().lt(current.encode_utf16())),
                    )?;
                    previous = Some(current);
                }
                for rule in rules.iter_mut().filter(|r| r["kind"] == "dynamic-cleanup") {
                    let mut actions = Vec::new();
                    for key in keys {
                        self.check_cancelled()?;
                        let action = package.migration(store, text(key, 4096)?)?;
                        fields(&action, &["key", "kind", "destinationKey", "precedence"])?;
                        check(
                            action["key"] == *key
                                && matches!(
                                    action["kind"].as_str(),
                                    Some("rewrite" | "delete" | "no-match")
                                ),
                        )?;
                        actions.push(action);
                    }
                    rule["actions"] = Value::Array(actions);
                }
            }
            self.unit(
                "worker.migration-apply",
                json!({"store":store,"rules":rules}),
            )?;
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keys_and_files_are_portable() {
        assert!(valid_key("config.example.v1"));
        assert!(file_path("cache/one.json").is_ok());
        for bad in [
            "../one", "C:/cache", "AUX.txt", "log/COM1", "two.", "one//two", "\\a", "/",
        ] {
            assert!(file_path(bad).is_err(), "{bad}");
        }
    }
}
