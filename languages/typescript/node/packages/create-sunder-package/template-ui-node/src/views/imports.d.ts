// esbuild emits view.css and bundles the two display fields into view.mjs.
declare module "*.css";

declare module "*.package.json" {
  export const id: string;
  export const name: string;
}
