-- Reserved actor recorded as the author of role changes made by CsSsg.AdminCli.
-- A real users row is required because user_role_history.author_id references users(id).
-- The fixed UUIDv5 matches AdminProvisioning.ProvisioningActorId in application code.
INSERT INTO users (id, email, pass_v2, pver)
VALUES ('2d29b6d9-6c38-5414-a355-e980fed7fcbe', 'cli-provisioning@system.invalid', '', 1)
ON CONFLICT (id) DO NOTHING;
