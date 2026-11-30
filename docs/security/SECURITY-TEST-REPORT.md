# Security test report

The security test classes carry `Category=Security`. Everything runs in CI on Linux (with real SSH, SFTP-only, FTP
and FTPS servers) and Windows; the tests that need those servers only run on Linux and do nothing on Windows. The
release workflow runs them as a gate, and each CI run's log shows the exact count passed.

Since the first report: the FTPS TLS 1.2 floor is set before connecting (not checked after login); one-connection
downloads cannot be made to write past their declared size or hang on a silent server; a reset connection is
retried; checkpoints must tile the file; a refused remembered password is removed; the browser pipe checks the
program on the other end; and the optional master password is tested for wrong passwords and tampering.

| Area | Test | What it proves |
|---|---|---|
| SSH host key | `Changed_host_key_stops_the_connection` | a changed key is always refused |
| | `Unknown_ssh_server_is_refused_when_nobody_can_approve` | unattended runs never trust a new server; clear error |
| TLS certificate | `Untrusted_tls_certificate_is_refused_until_approved` | self-signed FTPS cert refused, accepted only after approval |
| Downgrade | `Ftps_never_falls_back_to_plain_text` | server refuses TLS → stop before USER/PASS are sent |
| | `Plain_ftp_is_refused_until_confirmed` | plain FTP needs the per-server confirmation |
| | `Weak_algorithms_are_never_offered` | no SHA-1 KEX, CBC/3DES, hmac-sha1 or ssh-rsa in the SSH offer |
| Credential leakage | `Failed_login_message_never_holds_the_password` | exception text never contains the password |
| | `Saved_settings_never_hold_a_password` | settings JSON never holds a secret |
| | `Asks_once_then_keeps_it_in_memory_only`, `Remember_writes_to_disk_and_forget_removes_everywhere` | nothing on disk without Remember; Forget removes everywhere |
| Remote path traversal | `Ftp_command_injection_and_remote_traversal_are_refused`, `Fuzz_remote_names_...` (20,000 inputs) | one segment, no `..`, no control characters |
| Local traversal | `SafeName_cleans_hostile_names`, `PathInside_never_leaves_the_folder`, `Fuzz_local_names_...` (20,000) | device names, ADS, `..`, absolute paths contained |
| Links / junctions | `Symlinked_part_file_is_never_written_through`, `Linked_folder_inside_the_destination_is_refused`, `Windows_junction_inside_the_destination_is_refused`, `Planted_part_link_is_never_written_through` | never writes through a link (end to end on a real download) |
| Malformed responses | `Malformed_greeting_fails_cleanly`, `Endless_reply_without_line_end_does_not_hang` | hostile FTP server: fails within the timeout |
| | `Server_answering_the_wrong_range_...`, `Absurd_size_is_refused_without_allocating_it`, `Server_that_never_sends_data_is_given_up` | HTTP: wrong ranges, absurd sizes and silent servers fail cleanly |
| FTP command injection | as remote traversal (CR/LF refused before any command is built) | |
| Shell injection | `Shell_quoting_survives_a_real_shell` (150 fuzzed names through /bin/sh), `Shell_quote_never_lets_a_name_escape` | quoted names come back byte-for-byte; control characters refused |
| Recursive deletion | `No_recursive_delete_exists_anywhere` | no directory/recursive delete API or call exists |
| Resume corruption | `Source_change_mid_download_never_mixes_versions`, `Forged_or_damaged_checkpoint_is_ignored` (5 cases), `Cancelling_at_random_moments_never_corrupts_the_result` | never mixes versions; bad checkpoints restart clean; cancel/resume keeps the hash |
| Memory exhaustion | `Import_list_with_too_many_entries_is_refused`, `Oversized_json_list_is_refused_before_parsing`, `Fuzz_manifest_parser_only_fails_cleanly` | bounded input |
| Authentication failure | `Wrong_ssh_password_is_refused_and_forgotten`, `Rejected_secret_is_asked_again_...` | refused, forgotten, asked again |
| Tooling | `tests/security/test_vulnmgmt.py` (11 tests) | dedupe across tools, exceptions/expiry, stale DB, broken scanner output, missing SBOM = error |

## Fuzzing

Deterministic fuzz tests (seeded, reproducible) cover file names, remote paths, shell quoting and the import-list
parser. Coverage-guided fuzzing (SharpFuzz + libFuzzer on the HTTP range parser, FTP reply handling and checkpoint
JSON) is the next step; it needs a nightly job and is not in place yet.

## Not covered yet

- A live SSH agent (no agent in CI): agent sign-in is compiled and reviewed, not exercised.
- Remote symlink loops: VeraXfer lists one remote folder at a time and never recurses, so there is no loop to follow.
- Process sandboxing of transfer workers (AppContainer / restricted token): not implemented.
