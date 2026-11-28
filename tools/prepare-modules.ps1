$ErrorActionPreference='Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$presentation = 'http://schemas.microsoft.com/winfx/2006/xaml/presentation'
$xaml = 'http://schemas.microsoft.com/winfx/2006/xaml'
$utf8 = [Text.UTF8Encoding]::new($false)
function Write-Xml($document, $path) {
    [IO.File]::WriteAllText($path, $document.ToString(), $utf8)
}
foreach($module in @('CodexAccountManager','CodexTelegramNotifier','CodexUpdateManager')) {
    $directory=Join-Path $workspace ('src\'+$module)
    $app=[Xml.Linq.XDocument]::Load((Join-Path $directory 'App.xaml'))
    $dictionary=[Xml.Linq.XElement]::new([Xml.Linq.XName]::Get('ResourceDictionary',$presentation))
    $dictionary.SetAttributeValue([Xml.Linq.XName]::Get('x',[Xml.Linq.XNamespace]::Xmlns.NamespaceName),$xaml)
    foreach($element in @($app.Root.Element([Xml.Linq.XName]::Get('Application.Resources',$presentation)).Elements())) { $dictionary.Add([Xml.Linq.XElement]::new($element)) }
    Write-Xml ([Xml.Linq.XDocument]::new($dictionary)) (Join-Path $directory 'ModuleResources.xaml')
    $window=[Xml.Linq.XDocument]::Load((Join-Path $directory 'MainWindow.xaml'))
    $root=[Xml.Linq.XElement]::new([Xml.Linq.XName]::Get('UserControl',$presentation))
    $root.SetAttributeValue([Xml.Linq.XName]::Get('x',[Xml.Linq.XNamespace]::Xmlns.NamespaceName),$xaml)
    foreach($attribute in $window.Root.Attributes()) { if($attribute.IsNamespaceDeclaration -and $attribute.Name.LocalName -ne 'x') { $root.Add([Xml.Linq.XAttribute]::new($attribute)) } }
    $root.SetAttributeValue([Xml.Linq.XName]::Get('Class',$xaml),$module+'.ModulePage')
    $root.SetAttributeValue('UseLayoutRounding','True')
    $root.SetAttributeValue('SnapsToDevicePixels','True')
    $resources=[Xml.Linq.XElement]::new([Xml.Linq.XName]::Get('UserControl.Resources',$presentation))
    if($module -eq 'CodexTelegramNotifier') {
        $local=[Xml.Linq.XElement]::new($dictionary)
        $resources.Add($local)
    } else {
        foreach($element in @($window.Root.Element([Xml.Linq.XName]::Get('Window.Resources',$presentation)).Elements())) { $resources.Add([Xml.Linq.XElement]::new($element)) }
    }
    $root.Add($resources)
    foreach($element in $window.Root.Elements()) { if($element.Name.LocalName -ne 'Window.Resources') { $root.Add([Xml.Linq.XElement]::new($element)) } }
    $text=([Xml.Linq.XDocument]::new($root)).ToString().Replace('AncestorType=Window','AncestorType=UserControl')
    [IO.File]::WriteAllText((Join-Path $directory 'ModulePage.xaml'),$text,$utf8)
    if($module -eq 'CodexTelegramNotifier') {
        $settings=[Xml.Linq.XDocument]::Load((Join-Path $directory 'SettingsWindow.xaml'))
        $windowResources=[Xml.Linq.XElement]::new([Xml.Linq.XName]::Get('Window.Resources',$presentation))
        $windowResources.Add([Xml.Linq.XElement]::new($dictionary))
        $settings.Root.AddFirst($windowResources)
        $settings.Root.Attribute('Icon').Value='pack://application:,,,/CodexTelegramNotifier;component/Assets/notifier.ico'
        $settings.Root.Attribute('Style').Remove()
        Write-Xml $settings (Join-Path $directory 'SettingsWindow.xaml')
    }
}
