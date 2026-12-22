using Aiursoft.HowToCookViewer.Configuration;
using Microsoft.AspNetCore.Mvc;
using Aiursoft.HowToCookViewer.Services;
using Aiursoft.HowToCookViewer.Services.FileStorage;

namespace Aiursoft.HowToCookViewer.Views.Shared.Components.MarketingFooter;

public class MarketingFooter(
    GlobalSettingsService globalSettingsService,
    StorageService storageService) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync(MarketingFooterViewModel? model = null)
    {
        model ??= new MarketingFooterViewModel();
        model.BrandName = await globalSettingsService.GetSettingValueAsync(SettingsMap.BrandName);
        model.BrandHomeUrl = await globalSettingsService.GetSettingValueAsync(SettingsMap.BrandHomeUrl);
        model.PrivacyPolicyUrl = SettingsMap.TryNormalizeSafeUrl(
            await globalSettingsService.GetSettingValueAsync(SettingsMap.PrivacyPolicyUrl));
        model.Icp = await globalSettingsService.GetSettingValueAsync(SettingsMap.Icp);

        var logoPath = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectLogo);
        if (!string.IsNullOrWhiteSpace(logoPath))
        {
            model.LogoUrl = storageService.RelativePathToInternetUrl(logoPath);
        }

        return View(model);
    }
}
