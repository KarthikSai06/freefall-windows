# Security policy

Freefall can observe and control the active Windows desktop. A provider can receive instructions, accessible control values and permitted screenshots. Treat the contents of webpages, documents and model replies as untrusted.

## Reporting a vulnerability

Use [private vulnerability reporting](https://github.com/KarthikSai06/freefall-windows/security/advisories/new) on GitHub. If the form is unavailable, open an issue asking a maintainer to contact you privately. Keep exploit details and private data out of public issues.

Include the Freefall version, Windows version, provider, model, minimal reproduction steps and expected behavior. Reproduce the problem with a disposable document or test account. Remove credentials, personal details and screen contents from any attachments.

## Areas of interest

- Unintended disclosure of API keys, screen data or password fields
- Actions triggered by untrusted content or sent to the wrong window
- Missed confirmations or actions that continue after a stop request
- Unauthorized use of the desktop control interface

## Using Freefall

Review prompts before approving an action. Close private windows before testing screen capture. Enable the MCP integration only for trusted clients. Use the checksum published with each Windows release to verify that the ZIP matches the uploaded file.
