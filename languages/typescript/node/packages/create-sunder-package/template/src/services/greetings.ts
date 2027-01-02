import { defineService, type ServiceContext } from "@younics/sunder-sdk";
const packageName = "__SUNDER_PACKAGE_NAME_JSON__";

export interface GreetRequest { name: string }

export const greetings = defineService({
  async greet(request: GreetRequest, context: ServiceContext): Promise<string> {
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
