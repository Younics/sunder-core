// @ts-check
/** @param {string} input */
export function greetingName(input) {
  // The contract uses Unicode White_Space and counts scalar values.
  const space = /\p{White_Space}/u;
  let start = 0, end = input.length;
  while (start < end && space.test(input.charAt(start))) start++;
  while (end > start && space.test(input.charAt(end - 1))) end--;
  const name = input.slice(start, end) || "Sunder App";
  if (name.length > 512 || /\p{Surrogate}/u.test(name) || [...name].length > 256) return null;
  return name;
}
