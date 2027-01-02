//! Sunder package development.
//!
//! Build services with the `worker` feature on the Host. Compile the view
//! separately with `default-features = false` and `features = ["ui"]`.
#![cfg_attr(not(feature = "worker"), no_std)]
#![forbid(unsafe_code)]

#[cfg(feature = "worker")]
pub mod worker;

#[cfg(feature = "ui")]
pub mod ui;
