import { Component, DestroyRef, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { finalize, map, switchMap } from 'rxjs';
import { AccountContextService } from '../../core/membership/account-context.service';
import { MembershipService } from '../../core/membership/membership.service';

@Component({
  selector: 'app-membership-cancellation-page',
  imports: [RouterLink],
  template: `
    <section class="feature-page onboarding-page">
      <article class="foundation-card">
        <p class="eyebrow">FitHub membership</p>
        <h1>Checkout return</h1>
        @if (checking()) { <p role="status">Checking checkout status with Stripe…</p> }
        @if (message(); as detail) { <p role="status">{{ detail }}</p> }
        <div class="button-row">
          @if (paymentId) {
            <button type="button" class="primary-button" [disabled]="checking()" (click)="resolve()">Check again</button>
          }
          <a class="secondary-button" [routerLink]="context.destination()">Return to membership</a>
        </div>
      </article>
    </section>
  `,
})
export class MembershipCancellationPage {
  private readonly service = inject(MembershipService);
  protected readonly context = inject(AccountContextService);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  protected readonly paymentId = inject(ActivatedRoute).snapshot.queryParamMap.get('payment_id');
  protected readonly checking = signal(false);
  protected readonly message = signal<string | null>(null);

  constructor() {
    if (this.paymentId) this.resolve();
    else {
      this.message.set('This return link does not identify a checkout. Check your payment status before trying again.');
      this.context.ensureLoaded().pipe(takeUntilDestroyed(this.destroyRef)).subscribe({ error: () => undefined });
    }
  }

  protected resolve(): void {
    if (!this.paymentId || this.checking()) return;
    this.checking.set(true);
    this.message.set(null);
    this.service.cancelCheckout(this.paymentId).pipe(
      switchMap(result => this.context.refresh().pipe(map(() => result))),
      takeUntilDestroyed(this.destroyRef),
      finalize(() => this.checking.set(false)),
    ).subscribe({
      next: result => {
        if (result.confirmed) {
          void this.router.navigateByUrl(this.context.destination(), { replaceUrl: true });
        } else if (result.cancelled) {
          const destination = this.context.hasActiveMembership() ? '/membership' : this.context.destination();
          void this.router.navigateByUrl(destination, { replaceUrl: true });
        } else {
          this.message.set('Stripe has not confirmed that this checkout was cancelled. Check again before starting another checkout.');
        }
      },
      error: () => this.message.set('We could not verify this checkout. Try again before starting another checkout.'),
    });
  }
}
