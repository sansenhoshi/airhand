//! Paired-device presence and opaque end-to-end encrypted preview signaling.
use minicbor::{Decode, Encode};
use serde::{Deserialize, Serialize};
pub const CAPABILITY: u32 = 1;
pub const MAX_WATCHES: usize = 50;
pub const MAX_GRANTS: usize = 64;
pub const MAX_PREVIEW: usize = 256 * 1024;
pub const MAX_REQUEST: usize = 256;

#[derive(Debug, Clone, PartialEq, Eq, Encode, Decode)]
pub struct Grant {
    #[cbor(n(0), with = "minicbor::bytes")]
    pub hash: [u8; 32],
}
#[derive(Debug, Clone, PartialEq, Eq, Encode, Decode)]
pub struct Registration {
    #[cbor(n(0), with = "minicbor::bytes")]
    pub host_key: [u8; 32],
    #[n(1)]
    pub grants: Vec<Grant>,
    #[n(2)]
    pub preview: bool,
    #[cbor(n(3), with = "minicbor::bytes")]
    pub challenge: [u8; 16],
}
#[derive(Clone, Encode, Decode)]
pub struct Watch {
    #[n(0)]
    pub code: u32,
    #[cbor(n(1), with = "minicbor::bytes")]
    pub token: [u8; 32],
    #[cbor(n(2), with = "minicbor::bytes")]
    pub resume: Option<[u8; 16]>,
}
impl std::fmt::Debug for Watch {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Watch")
            .field("code", &self.code)
            .finish_non_exhaustive()
    }
}
#[derive(Debug, Clone, Copy, PartialEq, Eq, Encode, Decode, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
#[cbor(index_only)]
pub enum State {
    #[n(0)]
    Online,
    #[n(1)]
    Offline,
    #[n(2)]
    Unknown,
    #[n(3)]
    Unpaired,
}
#[derive(Debug, Clone, PartialEq, Eq, Encode, Decode, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Status {
    #[n(0)]
    pub code: u32,
    #[n(1)]
    pub state: State,
    #[n(2)]
    pub last_seen_ms: Option<u64>,
    #[n(3)]
    pub preview: bool,
    #[cbor(n(4), with = "minicbor::bytes")]
    pub challenge: Option<[u8; 16]>,
}
#[derive(Debug, Clone, Encode, Decode, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Preview {
    #[n(0)]
    pub width: u16,
    #[n(1)]
    pub height: u16,
    #[n(2)]
    pub captured_ms: u64,
    #[cbor(n(3), with = "minicbor::bytes")]
    pub png: Vec<u8>,
}
