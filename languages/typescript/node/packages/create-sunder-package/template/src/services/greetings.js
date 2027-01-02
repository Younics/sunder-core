// @ts-check
import { defineService } from "@younics/sunder-sdk";
const packageName = "__SUNDER_PACKAGE_NAME_JSON__";

/** @typedef {{ name: string }} GreetRequest */

export const greetings = defineService({
  /**
   * @param {GreetRequest} request
   * @param {import("@younics/sunder-sdk").ServiceContext} context
   * @returns {Promise<string>}
   */
  async greet(request, context) {
    context.signal.throwIfAborted();
    return `Hello from ${packageName}: ${request.name}`;
  },
}, {
  methods: { greet: { idempotency: "idempotent" } },
  constraints: {
    "GreetRequest.name": { minLength: 1, maxLength: 256 },
    "greet.result": { minLength: 1, maxLength: 1024 },
  },
});
