#![no_std]

use core::ffi::c_char;
use core::panic::PanicInfo;

#[panic_handler]
fn panic(_: &PanicInfo) -> ! { core::arch::wasm32::unreachable() }

// The adapter reads static, zero-terminated UTF-8 strings from this module's memory.
#[unsafe(no_mangle)]
pub extern "C" fn heading() -> *const c_char { c"Worker reply".as_ptr() }

#[unsafe(no_mangle)]
pub extern "C" fn placeholder() -> *const c_char { c"Sunder App".as_ptr() }

#[unsafe(no_mangle)]
pub extern "C" fn action(busy: i32) -> *const c_char {
    if busy == 0 { c"Say hello" } else { c"Sending…" }.as_ptr()
}
