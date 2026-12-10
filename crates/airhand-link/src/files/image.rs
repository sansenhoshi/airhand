use std::io::{Cursor, Read};

use airhand_proto::files::{ClipImage, FileEntry, FileError};
use bytes::Bytes;
use sha2::{Digest, Sha256};

use super::Provider;

pub(super) struct Png {
    pub metadata: ClipImage,
    bytes: Bytes,
}

fn dimensions(png: &[u8]) -> Option<(u32, u32)> {
    if png.get(..16)? != b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR" {
        return None;
    }
    Some((
        u32::from_be_bytes(png.get(16..20)?.try_into().ok()?),
        u32::from_be_bytes(png.get(20..24)?.try_into().ok()?),
    ))
}

pub fn image_matches(png: &[u8], image: &ClipImage) -> bool {
    image.valid()
        && png.len() == image.size as usize
        && dimensions(png) == Some((image.width, image.height))
        && <[u8; 32]>::from(Sha256::digest(png)) == image.png_sha256
}

impl Png {
    pub(super) fn new(bytes: Bytes) -> Option<Self> {
        let (width, height) = dimensions(&bytes)?;
        let mut metadata = ClipImage {
            width,
            height,
            size: u32::try_from(bytes.len()).ok()?,
            png_sha256: [0; 32],
        };
        if !metadata.valid() {
            return None;
        }
        metadata.png_sha256 = Sha256::digest(&bytes).into();
        Some(Self { metadata, bytes })
    }
}

impl Provider for Png {
    fn items(&self) -> Vec<FileEntry> {
        vec![self.metadata.entry()]
    }

    fn read_dir(&self, _: &[String]) -> Result<Vec<FileEntry>, FileError> {
        Err(FileError::Invalid)
    }

    fn open(&self, path: &[String], offset: u64) -> Result<(Box<dyn Read + Send>, FileEntry), FileError> {
        let entry = self.metadata.entry();
        if path != entry.path || offset > entry.size {
            return Err(FileError::Invalid);
        }
        let mut reader = Cursor::new(self.bytes.clone());
        reader.set_position(offset);
        Ok((Box::new(reader), entry))
    }
}
