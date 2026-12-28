//! The files that were read last stay in memory: an agent asks dozens of questions about one drawing, and to read a large
//! file takes longer than all the rest.

use std::ops::Deref;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, MutexGuard, OnceLock, PoisonError};
use std::time::{Duration, Instant, SystemTime};

use crate::ReadError;
use crate::file::{self, Document};
use crate::tables::Tables;

/// A drawing and one more beside it, such as the file with its section.
const FILES: usize = 2;
/// Together they take no more memory than this, by estimate.
const MOST_BYTES: usize = 1_500_000_000;
/// The memory is given back when nobody has asked about a file for so long.
const IDLE: Duration = Duration::from_secs(10 * 60);

/// A drawing that was read, with what is asked of the whole file again and again.
pub struct Opened {
    document: Document,
    /// By the millimetres in a unit.
    tables: Mutex<Vec<(f64, Arc<Tables>)>>,
}

impl Deref for Opened {
    type Target = Document;

    fn deref(&self) -> &Document {
        &self.document
    }
}

impl Opened {
    /// The tables of the model and of all the sheets.
    pub fn tables(&self, mm: f64, find: impl FnOnce() -> Result<Tables, ReadError>) -> Result<Arc<Tables>, ReadError> {
        let mut known = self.tables.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some((_, tables)) = known.iter().find(|(unit, _)| *unit == mm) {
            return Ok(tables.clone());
        }
        let found = Arc::new(find()?);
        known.push((mm, found.clone()));
        Ok(found)
    }
}

/// A file is the same while all of this is.
#[derive(Clone, Debug, PartialEq)]
struct Look {
    path: PathBuf,
    bytes: u64,
    changed: Option<SystemTime>,
}

/// Those who ask about a file that is being read wait for it instead of reading it too.
type Slot = Arc<OnceLock<Result<Arc<Opened>, ReadError>>>;

struct Kept {
    look: Look,
    slot: Slot,
    asked: Instant,
}

/// The one that was asked about last stands first.
pub struct Shelf {
    kept: Mutex<Vec<Kept>>,
    most_bytes: usize,
}

static SHELF: Shelf = Shelf::new(MOST_BYTES);

/// The drawing in this file: from memory while the file has not changed.
pub fn open(path: &Path) -> Result<Arc<Opened>, ReadError> {
    let opened = SHELF.open(path);
    SHELF.watch();
    opened
}

impl Shelf {
    const fn new(most_bytes: usize) -> Self {
        Shelf { kept: Mutex::new(Vec::new()), most_bytes }
    }

    fn lock(&self) -> MutexGuard<'_, Vec<Kept>> {
        self.kept.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn open(&self, path: &Path) -> Result<Arc<Opened>, ReadError> {
        let about = std::fs::metadata(path).map_err(|e| file::not_opened(path, &e))?;
        let look = Look { path: std::fs::canonicalize(path).unwrap_or_else(|_| path.to_owned()), bytes: about.len(), changed: about.modified().ok() };
        let slot = self.slot(&look);
        let read = slot.get_or_init(|| Ok(Arc::new(Opened { document: file::load(path)?, tables: Mutex::default() }))).clone();
        self.settle();
        read
    }

    fn slot(&self, look: &Look) -> Slot {
        let mut kept = self.lock();
        let known = kept.iter().position(|k| k.look == *look).map(|i| kept.remove(i).slot);
        // What the file was before it changed is of no use.
        kept.retain(|k| k.look.path != look.path);
        let slot = known.unwrap_or_default();
        kept.insert(0, Kept { look: look.clone(), slot: slot.clone(), asked: Instant::now() });
        kept.truncate(FILES);
        slot
    }

    /// Forgets the files that could not be read and those for which there is no room.
    fn settle(&self) {
        let mut taken = 0;
        self.lock().retain(|k| match k.slot.get() {
            Some(Ok(opened)) => {
                taken += opened.weight();
                taken <= self.most_bytes
            }
            Some(Err(_)) => false,
            None => true,
        });
    }

    fn forget(&self, idle: Duration) -> bool {
        let mut kept = self.lock();
        kept.retain(|k| k.asked.elapsed() < idle);
        kept.is_empty()
    }

    /// Gives back the memory of the files that nobody asks about.
    fn watch(&'static self) {
        static WATCHED: Mutex<bool> = Mutex::new(false);
        let mut watched = WATCHED.lock().unwrap_or_else(PoisonError::into_inner);
        if *watched {
            return;
        }
        let watch = || loop {
            std::thread::sleep(IDLE / 5);
            let mut watched = WATCHED.lock().unwrap_or_else(PoisonError::into_inner);
            if self.forget(IDLE) {
                *watched = false;
                return;
            }
        };
        *watched = std::thread::Builder::new().name("kept drawings".to_owned()).spawn(watch).is_ok();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn wall(y: f64) -> String {
        format!("0\nSECTION\n2\nENTITIES\n0\nLINE\n8\nWalls\n10\n0\n20\n{y}\n11\n1000\n21\n{y}\n0\nENDSEC\n0\nEOF\n")
    }

    #[test]
    fn a_file_is_read_again_only_when_it_changed() {
        let folder = std::env::temp_dir().join(format!("archi-kept-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        let file = |name: &str| folder.join(name);
        for name in ["one.dxf", "two.dxf", "three.dxf"] {
            std::fs::write(file(name), wall(0.0)).unwrap();
        }
        let shelf = Shelf::new(1_000_000);
        let first = shelf.open(&file("one.dxf")).unwrap();
        shelf.open(&file("two.dxf")).unwrap();
        assert!(Arc::ptr_eq(&first, &shelf.open(&file("one.dxf")).unwrap()), "both are kept");
        shelf.open(&file("three.dxf")).unwrap();
        assert!(Arc::ptr_eq(&first, &shelf.open(&file("one.dxf")).unwrap()), "the one that was asked about longest ago has gone");

        std::fs::write(file("one.dxf"), wall(25.0)).unwrap();
        let changed = shelf.open(&file("one.dxf")).unwrap();
        assert_eq!(changed.entities[0].number(20), Ok(Some(25.0)));
        assert_eq!(first.entities[0].number(20), Ok(Some(0.0)), "who reads the old one goes on with it");

        assert!(!shelf.forget(Duration::from_secs(600)));
        assert!(shelf.forget(Duration::ZERO));

        std::fs::write(file("two.dxf"), "nothing").unwrap();
        assert!(shelf.open(&file("two.dxf")).is_err() && shelf.open(&file("four.dxf")).is_err());
        assert!(shelf.lock().is_empty(), "a failure is not kept");

        let small = Shelf::new(1);
        let once = small.open(&file("one.dxf")).unwrap();
        assert!(!Arc::ptr_eq(&once, &small.open(&file("one.dxf")).unwrap()) && small.lock().is_empty(), "there is no room for it");
        std::fs::remove_dir_all(&folder).unwrap();
    }
}
