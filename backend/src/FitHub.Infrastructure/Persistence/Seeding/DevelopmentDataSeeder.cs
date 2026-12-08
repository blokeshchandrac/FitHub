using System.Data;
using System.Globalization;
using FitHub.Domain.Auditing;
using FitHub.Domain.Equipment;
using FitHub.Domain.Identity;
using FitHub.Domain.Memberships;
using FitHub.Domain.Parking;
using FitHub.Domain.Payments;
using FitHub.Domain.Workouts;
using FitHub.Domain.Communications;
using FitHub.Application.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using FitHub.Application.Equipment;

namespace FitHub.Infrastructure.Persistence.Seeding;

public sealed class DevelopmentDataSeeder(
    FitHubDbContext dbContext,
    RoleManager<IdentityRole<Guid>> roleManager,
    UserManager<ApplicationUser> userManager,
    IConfiguration configuration,
    IPasswordHasher<EquipmentDevice> equipmentDevicePasswordHasher,
    IPasswordHasher<ParkingCamera> parkingCameraPasswordHasher,
    ICardUidHasher cardUidHasher,
    ILogger<DevelopmentDataSeeder> logger)
{
    private static readonly string[] Roles = ["Member", "Trainer", "Administrator"];
    private const string ActiveEvaluatorEmail = "phase2.active-member@fithub.test";

    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        await dbContext.Database.MigrateAsync(cancellationToken);
        await SeedRolesAsync();
        var developmentBranchId = await SeedDevelopmentBranchAsync(cancellationToken);
        await SeedUsersAsync(developmentBranchId);
        await SeedMembershipPlansAsync(cancellationToken);
        await SeedDemoMembershipsAsync(cancellationToken);
        await RestoreExpiredEvaluatorMembershipAsync(cancellationToken);
        await SeedExercisesAsync(cancellationToken);
        await SeedEquipmentAsync(cancellationToken);
        await SeedEquipmentDevicesAndCardAsync(cancellationToken);
        await SeedParkingSpacesAsync(cancellationToken);
        await SeedParkingCameraAsync(cancellationToken);
    }

    private async Task SeedRolesAsync()
    {
        foreach (var role in Roles)
        {
            if (!await roleManager.RoleExistsAsync(role))
            {
                EnsureSucceeded(await roleManager.CreateAsync(new IdentityRole<Guid>(role)), $"create role '{role}'");
            }
        }
    }

    private async Task SeedUsersAsync(Guid developmentBranchId)
    {
        var password = configuration["SeedData:DemoPassword"];
        if (string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning("Demo users were not seeded because SeedData:DemoPassword is not configured.");
            return;
        }

        var accounts = configuration.GetSection("SeedData:Accounts").Get<DemoAccountOptions[]>() ?? [];
        foreach (var account in accounts)
        {
            if (!Roles.Contains(account.Role, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"Development seed role '{account.Role}' is not supported.");
            }

            await EnsureUserAsync(account.Email, account.FirstName, account.LastName, account.Role, password, developmentBranchId);
        }
    }

    private async Task EnsureUserAsync(string email, string firstName, string lastName, string role, string password, Guid developmentBranchId)
    {
        var user = await userManager.FindByEmailAsync(email);
        if (user is null)
        {
            user = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FirstName = firstName,
                LastName = lastName
            };

            EnsureSucceeded(await userManager.CreateAsync(user, password), $"create demo user '{email}'");
        }

        if (!await userManager.IsInRoleAsync(user, role))
        {
            EnsureSucceeded(await userManager.AddToRoleAsync(user, role), $"assign role '{role}' to '{email}'");
        }

        var updateRequired = false;
        if (role == "Member" && (user.ConsentAcceptedAtUtc is null || user.ConsentVersion is null))
        {
            user.RecordRegistrationConsent(DateTimeOffset.UtcNow, RegistrationConsent.CurrentVersion);
            updateRequired = true;
        }

        if (!user.OnboardingCompleted || user.ExperienceLevel is null
            || user.PlannedTrainingDays == TrainingDaySchedule.None || user.PreferredGymBranchId is null)
        {
            user.MarkOnboardingCompleteForSeed(developmentBranchId, DateTimeOffset.UtcNow);
            updateRequired = true;
        }

        if (updateRequired)
            EnsureSucceeded(await userManager.UpdateAsync(user), $"update demo account '{email}'");

        if (role == AuthorizationPolicies.Member)
        {
            var existingCategories = await dbContext.NotificationPreferences
                .Where(item => item.UserId == user.Id)
                .Select(item => item.Category)
                .ToListAsync();
            var missingCategories = Enum.GetValues<NotificationType>().Except(existingCategories);
            dbContext.NotificationPreferences.AddRange(missingCategories.Select(category => new NotificationPreference(user.Id, category)));
            await dbContext.SaveChangesAsync();
        }
    }

    private async Task<Guid> SeedDevelopmentBranchAsync(CancellationToken cancellationToken)
    {
        const string code = "DEMO";
        var branch = await dbContext.GymBranches.SingleOrDefaultAsync(item => item.Code == code, cancellationToken);
        if (branch is null)
        {
            branch = new GymBranch(code, "FitHub Demonstration Branch");
            dbContext.GymBranches.Add(branch);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        return branch.Id;
    }

    private async Task SeedMembershipPlansAsync(CancellationToken cancellationToken)
    {
        var monthly = await dbContext.MembershipPlans.SingleOrDefaultAsync(plan => plan.Name == "Monthly", cancellationToken);
        if (monthly is null)
            dbContext.MembershipPlans.Add(new MembershipPlan { Name = "Monthly", Description = "Flexible monthly membership", Price = 29.90m, BillingPeriodMonths = 1 });
        else if (monthly.Description == "Flexible monthly membership" && monthly.BillingPeriodMonths == 1 && monthly.Price == 49.90m)
            monthly.Update("Monthly", monthly.Description, 29.90m, 1);

        if (!await dbContext.MembershipPlans.AnyAsync(plan => plan.Name == "Annual", cancellationToken))
            dbContext.MembershipPlans.Add(new MembershipPlan { Name = "Annual", Description = "Twelve-month membership", Price = 499.00m, BillingPeriodMonths = 12 });
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task SeedDemoMembershipsAsync(CancellationToken cancellationToken)
    {
        var accounts = configuration.GetSection("SeedData:Accounts").Get<DemoAccountOptions[]>() ?? [];
        var activeAccounts = accounts.Where(account =>
                account.Role == "Member" && account.MembershipState == "Active")
            // Configuration providers merge array indexes instead of replacing the
            // entire array. Deduplicate by stable email so an environment-specific
            // override can never enqueue the same synthetic payment twice.
            .DistinctBy(account => account.Email, StringComparer.OrdinalIgnoreCase);
        var plan = await dbContext.MembershipPlans.SingleOrDefaultAsync(item => item.Name == "Monthly", cancellationToken);
        if (plan is null) return;

        foreach (var account in activeAccounts)
        {
            var user = await userManager.FindByEmailAsync(account.Email);
            if (user is null) continue;

            var now = DateTimeOffset.UtcNow;
            var membership = await dbContext.Memberships
                .OrderByDescending(item => item.EndsAt)
                .FirstOrDefaultAsync(item => item.UserId == user.Id, cancellationToken);
            if (membership is null)
            {
                membership = new Membership(user.Id, plan.Id, now.AddDays(-7), now.AddMonths(plan.BillingPeriodMonths));
                membership.Activate(now.AddDays(-7), now.AddMonths(plan.BillingPeriodMonths));
                dbContext.Memberships.Add(membership);
            }
            else if (!membership.IsActiveAt(now)
                && !string.Equals(configuration["SeedData:Mode"], "Evaluation", StringComparison.Ordinal))
            {
                membership.Activate(now.AddDays(-7), now.AddMonths(plan.BillingPeriodMonths));
            }

            var providerReference = $"demo-seed-{user.Id:N}";
            var seededPayment = await dbContext.Payments.SingleOrDefaultAsync(item => item.ProviderReference == providerReference, cancellationToken);
            if (seededPayment is null)
            {
                var payment = new Payment
                {
                    UserId = user.Id,
                    Membership = membership,
                    MembershipPlanId = plan.Id,
                    PurchaseKind = MembershipPurchaseKind.Purchase,
                    Amount = plan.Price,
                    Currency = "EUR",
                    ProviderReference = providerReference,
                    IsSeededDemo = true
                };
                payment.MarkSucceeded(now.AddDays(-7));
                dbContext.Payments.Add(payment);
            }
            else if (!seededPayment.IsSeededDemo)
            {
                seededPayment.IsSeededDemo = true;
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task RestoreExpiredEvaluatorMembershipAsync(CancellationToken cancellationToken)
    {
        if (configuration["SeedData:Mode"] != "Evaluation" ||
            configuration["SeedData:PriyaEvaluatorAccessUntilUtc"] is not { Length: > 0 } configuredEnd)
            return;

        if (!DateTimeOffset.TryParseExact(configuredEnd, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var end))
            throw new InvalidOperationException("SeedData:PriyaEvaluatorAccessUntilUtc must use yyyy-MM-ddTHH:mm:ssZ.");
        if (end <= DateTimeOffset.UtcNow)
            return;
        if (end > DateTimeOffset.UtcNow.AddDays(90))
            throw new InvalidOperationException("Evaluator access cannot be granted for more than 90 days.");

        var account = await userManager.FindByEmailAsync(ActiveEvaluatorEmail);
        if (account is null || !await userManager.IsInRoleAsync(account, AuthorizationPolicies.Member))
            return;
        var userId = account.Id;

        // The fixed cutoff and serializable transaction prevent a restart or overlapping
        // deployment from extending the window or creating a second grant.
        await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            var membership = await dbContext.Memberships.AsNoTracking().Where(item => item.UserId == userId)
                .OrderByDescending(item => item.EndsAt).FirstOrDefaultAsync(cancellationToken);
            var seedReference = $"demo-seed-{userId:N}";
            var seeded = await dbContext.Payments.AsNoTracking().AnyAsync(item =>
                item.UserId == userId && item.IsSeededDemo && item.ProviderReference == seedReference,
                cancellationToken);
            if (membership is null || membership.EndsAt > now ||
                membership.Status is not (MembershipStatus.Active or MembershipStatus.Expired) ||
                !seeded || end <= now)
                return;

            var grant = new Membership(userId, membership.MembershipPlanId, now, end);
            grant.Activate(now, end);
            var audit = new AuditLog
            {
                UserId = userId,
                Action = "EvaluatorMembershipRestored",
                EntityType = nameof(Membership),
                EntityId = grant.Id,
                Details = "Time-limited synthetic evaluator access; no payment was created.",
                OccurredAt = now
            };
            dbContext.AddRange(grant, audit);
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            finally
            {
                // Discard only the attempted grant and audit before an execution-strategy retry.
                dbContext.Entry(grant).State = EntityState.Detached;
                dbContext.Entry(audit).State = EntityState.Detached;
            }
        });
    }

    private async Task SeedExercisesAsync(CancellationToken cancellationToken)
    {
        if (await dbContext.Exercises.AnyAsync(cancellationToken)) return;

        dbContext.Exercises.AddRange(
            new Exercise { Name = "Back Squat", MuscleGroup = "Legs", Equipment = "Barbell", Instructions = "Keep the torso braced and descend under control." },
            new Exercise { Name = "Bench Press", MuscleGroup = "Chest", Equipment = "Barbell and bench", Instructions = "Maintain stable shoulder blades throughout the press." },
            new Exercise { Name = "Lat Pulldown", MuscleGroup = "Back", Equipment = "Cable machine", Instructions = "Pull toward the upper chest without swinging." });
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task SeedEquipmentAsync(CancellationToken cancellationToken)
    {
        var required = new[]
        {
            new { Code = "TREAD-001", Name = "Treadmill", Location = "Cardio zone" },
            new { Code = "BIKE-001", Name = "Exercise bike", Location = "Cardio zone" },
            new { Code = "RACK-001", Name = "Power rack", Location = "Strength zone" },
            new { Code = "CABLE-001", Name = "Cable machine", Location = "Strength zone" }
        };
        var existingCodes = await dbContext.Equipment.Select(item => item.Code).ToListAsync(cancellationToken);
        dbContext.Equipment.AddRange(required
            .Where(item => !existingCodes.Contains(item.Code, StringComparer.Ordinal))
            .Select(item => new Equipment(item.Code, item.Name) { Location = item.Location }));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task SeedEquipmentDevicesAndCardAsync(CancellationToken cancellationToken)
    {
        var credential = configuration["SeedData:EquipmentDeviceCredential"];
        if (!string.IsNullOrWhiteSpace(credential))
        {
            var equipment = await dbContext.Equipment.OrderBy(x => x.Code).ToListAsync(cancellationToken);
            foreach (var item in equipment.Where(item => !dbContext.EquipmentDevices.Any(device => device.EquipmentId == item.Id)))
            {
                var device = new EquipmentDevice(item.Id, $"SIM-{item.Code}", "pending");
                device.SetCredentialHash(equipmentDevicePasswordHasher.HashPassword(device, credential));
                dbContext.EquipmentDevices.Add(device);
            }
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        else logger.LogWarning("Equipment devices were not seeded because SeedData:EquipmentDeviceCredential is not configured.");

        var cardUid = configuration["SeedData:MemberCardUid"];
        var memberEmail = configuration.GetSection("SeedData:Accounts").Get<DemoAccountOptions[]>()?.FirstOrDefault(x => x.Role == "Member")?.Email;
        var member = string.IsNullOrWhiteSpace(memberEmail) ? null : await userManager.FindByEmailAsync(memberEmail);
        if (!string.IsNullOrWhiteSpace(cardUid) && member is not null)
        {
            var hash = cardUidHasher.Hash(cardUid);
            if (!await dbContext.MemberAccessCards.AnyAsync(x => x.UidHash == hash, cancellationToken)) dbContext.MemberAccessCards.Add(new MemberAccessCard(member.Id, hash));
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task SeedParkingSpacesAsync(CancellationToken cancellationToken)
    {
        var required = Enumerable.Range(0, 3)
            .SelectMany(row => Enumerable.Range(1, 4).Select(number => new { Code = $"P-{(char)('A' + row)}{number}", Zone = $"Simulation row {(char)('A' + row)}" }))
            .ToArray();
        var existing = await dbContext.ParkingSpaces.Select(x => x.Code).ToListAsync(cancellationToken);
        dbContext.ParkingSpaces.AddRange(required
            .Where(item => !existing.Contains(item.Code, StringComparer.Ordinal))
            .Select(item => new ParkingSpace(item.Code, item.Zone)));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task SeedParkingCameraAsync(CancellationToken cancellationToken)
    {
        var credential=configuration["SeedData:ParkingCameraCredential"];
        if(string.IsNullOrWhiteSpace(credential)){logger.LogWarning("Parking camera was not seeded because SeedData:ParkingCameraCredential is not configured.");return;}
        const string cameraCode="SIM-PARK-CAMERA-01";
        if(await dbContext.ParkingCameras.AnyAsync(x=>x.CameraCode==cameraCode,cancellationToken))return;
        var camera=new ParkingCamera(cameraCode,"pending");camera.SetCredentialHash(parkingCameraPasswordHasher.HashPassword(camera,credential));dbContext.ParkingCameras.Add(camera);await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static void EnsureSucceeded(IdentityResult result, string operation)
    {
        if (result.Succeeded) return;

        throw new InvalidOperationException($"Failed to {operation}: {string.Join("; ", result.Errors.Select(error => error.Description))}");
    }

    private sealed class DemoAccountOptions
    {
        public string Email { get; init; } = string.Empty;
        public string FirstName { get; init; } = string.Empty;
        public string LastName { get; init; } = string.Empty;
        public string Role { get; init; } = string.Empty;
        public string MembershipState { get; init; } = "None";
    }
}
