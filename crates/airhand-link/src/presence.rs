//! Presence capabilities and preview keys derive from the paired static identities.
//! The relay receives only authorization hashes/tokens and opaque preview ciphertext.
use crate::secure::Identity;
use airhand_proto::{
    handshake::PublicKey,
    presence::{Grant, MAX_PREVIEW, Preview, Registration},
};
use anyhow::{Context, Result, bail};
use curve25519_dalek::MontgomeryPoint;
use aws_lc_rs::{
    aead::{AES_256_GCM, Aad, LessSafeKey, Nonce, UnboundKey},
    hkdf,
};
use sha2::{Digest, Sha256};

pub fn now_ms() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |d| d.as_millis() as u64)
}
pub fn token_hash(token: &[u8; 32]) -> [u8; 32] {
    Sha256::digest(token).into()
}
pub struct Keys {
    token: [u8; 32],
    request: [u8; 32],
    reply: [u8; 32],
}
struct Length;
impl hkdf::KeyType for Length {
    fn len(&self) -> usize {
        32
    }
}
impl Keys {
    fn derive(
        me: &Identity,
        peer: &PublicKey,
        code: u32,
        host: &PublicKey,
        controller: &PublicKey,
    ) -> Result<Self> {
        let shared = MontgomeryPoint(*peer).mul_clamped(*me.private()).to_bytes();
        if shared == [0; 32] {
            bail!("non-contributory presence peer key");
        }
        let salt = hkdf::Salt::new(hkdf::HKDF_SHA256, b"airhand paired device presence v1");
        let prk = salt.extract(&shared);
        let code = code.to_le_bytes();
        let key = |purpose: &[u8]| -> Result<[u8; 32]> {
            let context = [
                purpose,
                code.as_slice(),
                host.as_slice(),
                controller.as_slice(),
            ];
            let okm = prk
                .expand(&context, Length)
                .map_err(|_| anyhow::anyhow!("presence key expansion"))?;
            let mut out = [0; 32];
            okm.fill(&mut out)
                .map_err(|_| anyhow::anyhow!("presence key derivation"))?;
            Ok(out)
        };
        Ok(Self {
            token: key(b"watch authorization")?,
            request: key(b"preview request")?,
            reply: key(b"preview reply")?,
        })
    }
    pub fn controller(me: &Identity, host: &PublicKey, code: u32) -> Result<Self> {
        Self::derive(me, host, code, host, me.public())
    }
    pub fn host(me: &Identity, controller: &PublicKey, code: u32) -> Result<Self> {
        Self::derive(me, controller, code, me.public(), controller)
    }
    pub fn token(&self) -> [u8; 32] {
        self.token
    }
    fn seal(key: &[u8; 32], id: u64, mut plain: Vec<u8>) -> Result<Vec<u8>> {
        let nonce: [u8; 12] = rand::random();
        let cipher = LessSafeKey::new(
            UnboundKey::new(&AES_256_GCM, key).map_err(|_| anyhow::anyhow!("preview key"))?,
        );
        cipher
            .seal_in_place_append_tag(
                Nonce::assume_unique_for_key(nonce),
                Aad::from(id.to_le_bytes()),
                &mut plain,
            )
            .map_err(|_| anyhow::anyhow!("preview encryption"))?;
        let mut result = nonce.to_vec();
        result.extend_from_slice(&plain);
        Ok(result)
    }
    fn open(key: &[u8; 32], id: u64, encrypted: &[u8]) -> Result<Vec<u8>> {
        if encrypted.len() < 28 || encrypted.len() > MAX_PREVIEW + 256 {
            bail!("preview cipher size");
        }
        let nonce: [u8; 12] = encrypted[..12].try_into().unwrap();
        let mut data = encrypted[12..].to_vec();
        let key = LessSafeKey::new(
            UnboundKey::new(&AES_256_GCM, key).map_err(|_| anyhow::anyhow!("preview key"))?,
        );
        let plain = key
            .open_in_place(
                Nonce::assume_unique_for_key(nonce),
                Aad::from(id.to_le_bytes()),
                &mut data,
            )
            .map_err(|_| anyhow::anyhow!("preview authentication failed"))?;
        Ok(plain.to_vec())
    }
    pub fn request(&self, id: u64, challenge: &[u8; 16]) -> Result<Vec<u8>> {
        Self::seal(&self.request, id, challenge.to_vec())
    }
    pub fn accept_request(&self, id: u64, cipher: &[u8], challenge: &[u8; 16]) -> Result<()> {
        let plain = Self::open(&self.request, id, cipher)?;
        if plain != challenge {
            bail!("expired preview registration");
        }
        Ok(())
    }
    pub fn reply(&self, id: u64, preview: &Preview) -> Result<Vec<u8>> {
        validate_preview(preview)?;
        Self::seal(&self.reply, id, airhand_proto::minicbor::to_vec(preview)?)
    }
    pub fn open_reply(&self, id: u64, cipher: &[u8]) -> Result<Preview> {
        let plain = Self::open(&self.reply, id, cipher)?;
        let preview = airhand_proto::minicbor::decode(&plain).context("preview payload")?;
        validate_preview(&preview)?;
        Ok(preview)
    }
}
impl Drop for Keys {
    fn drop(&mut self) {
        self.token.fill(0);
        self.request.fill(0);
        self.reply.fill(0);
    }
}
pub fn registration(
    me: &Identity,
    code: u32,
    peers: impl IntoIterator<Item = PublicKey>,
    challenge: [u8; 16],
    preview: bool,
) -> Registration {
    let grants = peers
        .into_iter()
        .take(airhand_proto::presence::MAX_GRANTS)
        .filter_map(|peer| Keys::host(me, &peer, code).ok())
        .map(|keys| Grant {
            hash: token_hash(&keys.token()),
        })
        .collect();
    Registration {
        host_key: *me.public(),
        grants,
        challenge,
        preview,
    }
}
pub fn validate_preview(preview: &Preview) -> Result<()> {
    let p = &preview.png;
    if p.len() < 24 || p.len() > MAX_PREVIEW || p[..8] != *b"\x89PNG\r\n\x1a\n" {
        bail!("invalid preview PNG");
    }
    let w = u32::from_be_bytes(p[16..20].try_into().unwrap());
    let h = u32::from_be_bytes(p[20..24].try_into().unwrap());
    if w == 0
        || h == 0
        || w > 640
        || h > 360
        || w != u32::from(preview.width)
        || h != u32::from(preview.height)
    {
        bail!("preview dimensions exceed budget");
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn paired_tokens_agree_and_preview_auth_is_bound_to_identity_code_direction_and_request() {
        let host = Identity::generate();
        let controller = Identity::generate();
        let outsider = Identity::generate();
        let a = Keys::controller(&controller, host.public(), 123456).unwrap();
        let b = Keys::host(&host, controller.public(), 123456).unwrap();
        assert_eq!(a.token(), b.token());
        let challenge = [7; 16];
        let cipher = a.request(9, &challenge).unwrap();
        b.accept_request(9, &cipher, &challenge).unwrap();
        assert!(b.accept_request(10, &cipher, &challenge).is_err());
        assert!(b.accept_request(9, &cipher, &[8; 16]).is_err());
        assert!(
            Keys::host(&host, outsider.public(), 123456)
                .unwrap()
                .accept_request(9, &cipher, &challenge)
                .is_err()
        );
        assert!(
            Keys::host(&host, controller.public(), 654321)
                .unwrap()
                .accept_request(9, &cipher, &challenge)
                .is_err()
        );
        assert!(Keys::controller(&controller, &[0; 32], 123456).is_err());
    }
}
