import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter, Router } from '@angular/router';
import { MembershipCancellationPage } from './membership-cancellation-page';

describe('MembershipCancellationPage', () => {
  const paymentId = '97990b27-9fa0-4077-92d3-afc138fa9bf0';
  const endpoint = `/api/membership/checkout/${paymentId}/cancel`;
  let query: Record<string, string>;

  beforeEach(() => {
    query = { payment_id: paymentId };
    TestBed.configureTestingModule({
      imports: [MembershipCancellationPage],
      providers: [
        provideRouter([]), provideHttpClient(), provideHttpClientTesting(),
        {
          provide: ActivatedRoute,
          useFactory: () => ({ snapshot: { queryParamMap: convertToParamMap(query) } }),
        },
      ],
    });
  });

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('resolves only the returned payment and refreshes access before navigating to plans', () => {
    const navigation = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    const fixture = TestBed.createComponent(MembershipCancellationPage);
    const http = TestBed.inject(HttpTestingController);
    fixture.detectChanges();

    expect(navigation).not.toHaveBeenCalled();
    const checkout = http.expectOne({ method: 'POST', url: endpoint });
    checkout.flush({ confirmed: false, changed: true, cancelled: true, message: 'Unpaid checkout was cancelled.' });
    expect(navigation).not.toHaveBeenCalled();
    http.expectOne('/api/membership').flush(overview('None'));
    expect(navigation).toHaveBeenCalledWith('/membership/choose', { replaceUrl: true });
  });

  it('routes to the dashboard if Stripe confirmed a completed payment instead', () => {
    const navigation = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    TestBed.createComponent(MembershipCancellationPage);
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(endpoint).flush({ confirmed: true, cancelled: false, changed: true });
    http.expectOne('/api/membership').flush(overview('Active'));
    expect(navigation).toHaveBeenCalledWith('/dashboard', { replaceUrl: true });
  });

  it('does not claim cancellation or navigate away when the provider is unavailable', () => {
    const navigation = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    const fixture = TestBed.createComponent(MembershipCancellationPage);
    TestBed.inject(HttpTestingController).expectOne(endpoint)
      .flush({}, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('We could not verify this checkout.');
    expect(fixture.nativeElement.textContent).not.toContain('No charge was made');
    expect(navigation).not.toHaveBeenCalled();
  });

  it('does not issue a cancellation for a legacy return that lacks a payment ID', () => {
    query = {};
    const fixture = TestBed.createComponent(MembershipCancellationPage);
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/membership').flush(overview('PendingPayment'));
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('does not identify a checkout');
    http.expectNone(request => request.method === 'POST');
  });

  function overview(effectiveState: string) {
    return { effectiveState, currentMembership: null, plans: [], payments: [] };
  }
});
