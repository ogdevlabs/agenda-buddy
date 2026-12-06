# Deploy identity hardening — operator runbook

The GitHub Actions deploy identity (`github-actions-<env>`, `infra/terraform/environment/main.tf`) holds
**Contributor + User Access Administrator at subscription scope**. The scope cannot be narrowed: Aspire's generated
Bicep targets the subscription and creates the resource group itself. What *can* be removed is the escalation path —
User Access Administrator lets the identity grant itself, or anyone else, **Owner**.

Both steps below need a human. Neither can safely be done by CI or merged as code alone.

## 1. Only `main` may deploy to the `dev` GitHub Environment

**Why:** the `dev` environment has no deployment-branch policy. The federated credential trusts
`repo:<owner>/<repo>:environment:dev`, so a job on **any branch** that declares `environment: dev` can mint that
identity's token. Every legitimate user of the environment already runs from `main`:
- `deploy-dev` runs on push to `main`;
- the schedule-triggered workflows run on the default branch;
- the dispatch workflows are run from `main`.

**How (repository admin):**

```bash
# Settings → Environments → dev → Deployment branches and tags → "Selected branches and tags" → add `main`.
# Or via the REST API, with a token that has repository administration rights:
curl -X PUT -H "Authorization: Bearer $TOKEN" -H "Accept: application/vnd.github+json" \
  https://api.github.com/repos/ogdevlabs/agenda-buddy/environments/dev \
  -d '{"deployment_branch_policy":{"protected_branches":false,"custom_branch_policies":true}}'
curl -X POST -H "Authorization: Bearer $TOKEN" -H "Accept: application/vnd.github+json" \
  https://api.github.com/repos/ogdevlabs/agenda-buddy/environments/dev/deployment-branch-policies \
  -d '{"name":"main","type":"branch"}'
```

Repeat for `staging` when it is created. **Verify:** dispatch `dev-env-start.yml` from a non-`main` branch; it must
fail with "Branch is not allowed to deploy to dev".

## 2. Forbid the deploy identity from assigning privileged roles

**Why:** with User Access Administrator alone, a compromised workflow run can make any principal Owner of the
subscription. The deploy only needs to create *ordinary* role assignments, such as the container apps' `AcrPull`
and the storage data roles. The condition below is Microsoft's published "all roles except privileged
administrator roles" template.

⚠️ **Do not merge this as a Terraform change and let CI apply it.** Adding `condition` to
`azurerm_role_assignment.user_access_administrator` forces a **replacement**. `deploy.yml` runs
`terraform apply` unattended as the deploy identity itself, so it would delete its own User Access Administrator
assignment first and then be unable to recreate it. Every later deploy would fail until a human re-applied.

**How (subscription Owner, from a workstation):**

1. Add the condition to `infra/terraform/environment/main.tf` on a branch:

   ```hcl
   resource "azurerm_role_assignment" "user_access_administrator" {
     scope                = "/subscriptions/${var.subscription_id}"
     role_definition_name = "User Access Administrator"
     principal_id         = azuread_service_principal.deploy.object_id
     condition_version    = "2.0"
     # Owner, User Access Administrator, Role Based Access Control Administrator.
     condition = <<-EOT
       (
        (
         !(ActionMatches{'Microsoft.Authorization/roleAssignments/write'})
        )
        OR
        (
         @Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAllValues:GuidNotEquals {8e3af657-a8ff-443c-a75c-2fe8c4bcb635, 18d7d88d-d35e-4fb5-a5c3-7773c20a72d9, f58310d9-a9f6-439a-9e8d-f62e7b41a168}
        )
       )
       AND
       (
        (
         !(ActionMatches{'Microsoft.Authorization/roleAssignments/delete'})
        )
        OR
        (
         @Resource[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAllValues:GuidNotEquals {8e3af657-a8ff-443c-a75c-2fe8c4bcb635, 18d7d88d-d35e-4fb5-a5c3-7773c20a72d9, f58310d9-a9f6-439a-9e8d-f62e7b41a168}
        )
       )
     EOT
   }
   ```

2. **Pause unattended deploys** so CI cannot apply the branch's plan first: set the repository variable
   `AUTO_DEPLOY_DEV=false`.
3. Run `terraform apply` for the environment yourself, authenticated as an Owner. It replaces the assignment, and the
   new conditional one is created by you, not by the identity it restricts.
4. Merge the branch. CI's next `terraform plan` sees no difference.
5. Dispatch `deploy.yml` with `provision: true` once, to prove azd's own role assignments still succeed under the
   condition. Then set `AUTO_DEPLOY_DEV` back.

**Verify:** `az role assignment create --assignee <some-test-principal> --role Owner --scope /subscriptions/<id>`,
run as the deploy identity, must fail with `AuthorizationFailed`.
