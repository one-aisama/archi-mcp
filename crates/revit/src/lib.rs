//! Client of the Archi add-in: finds running Revits by their named pipes and talks to them,
//! one JSON object per line. Every wait has a limit.

mod client;
mod error;
#[cfg(feature = "fake")]
pub mod fake;
mod pipe;
mod system;

pub use client::{Client, Instance, Limits, Ping};
pub use error::Error;
