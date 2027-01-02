# First service and view

The starter shows a single round trip to a Host Worker. The example package is
`example.copper`, version `1.0.0`, named **Copper & Ink**. The build tool generates
the [RPC V1 descriptor](greetings.rpc.json) from the service definition. For
another package, substitute its ID in `contractId` and use its version before
canonical serialization. Authors edit `src/services/` and `src/views/`; generated
descriptors and transport code stay in build output.

* The private provider is `<id>.greetings.provider`, with audience `owner`.
  The service accepts `{"name":"Ada"}` and returns `Hello from Copper & Ink: Ada`.
  Requests require exactly one field. Validate the incoming name and outgoing
  reply at the service boundary even when there is no UI.
* The view `<id>.main` opens at `/<id>.main`, uses `assets/icon.png`, and requests
  only `<id>.greetings:greetings:greet`. Its contract actions are `discover` and
  `invoke`. Settings, links, content, callbacks and Stack providers are absent.
* On opening, greet `Sunder App`. On Enter or **Say hello**, trim Unicode
  `White_Space` from each end, preserve interior spaces and use `Sunder App` for
  an empty result. U+0085 is whitespace; U+FEFF is not. Count Unicode scalar
  values after trimming. Accept 256 supplementary characters. For 257, preserve
  the input, show a validation error and send nothing.
* Send once per activation. Ignore auto-repeat, composition and input while a
  request is pending. Announce the reply, keep the input on failure, enable
  retry and cancel outstanding work when closing. A late reply cannot update a
  disposed view.

The release check compares the actual descriptor bytes and permissions in
packaged starters. Exercise the same controls on Desktop and a paired Browser.
Transports and UI frameworks may differ; these behaviors remain the same.
