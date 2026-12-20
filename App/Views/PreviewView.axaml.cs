using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using Loaf.Services;
using Loaf.ViewModels;

namespace Loaf.Views;

/// <summary>Puts the preview's text into the code editor, coloured by its TextMate grammar in the window's theme.</summary>
public sealed partial class PreviewView : UserControl
{
	private readonly TextEditor mEditor;
	private readonly TextMateColorizer mColorizer;
	private PreviewViewModel? mModel;

	public PreviewView()
	{
		InitializeComponent();
		mEditor = this.FindControl<TextEditor>("Editor")!;
		mEditor.Options.EnableHyperlinks = false;
		mEditor.Options.EnableEmailHyperlinks = false;
		mEditor.Options.AllowScrollBelowDocument = false;
		mEditor.Options.HighlightCurrentLine = false;
		mEditor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(0x50, 0xE9, 0xA8, 0x56));
		mEditor.TextArea.LeftMargins.Add(new Control { Width = 12 });
		mColorizer = new TextMateColorizer(mEditor.TextArea.TextView);
		mEditor.TextArea.TextView.LineTransformers.Add(mColorizer);
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		ActualThemeVariantChanged += OnThemeChanged;
		ApplyTheme();
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		ActualThemeVariantChanged -= OnThemeChanged;
		base.OnDetachedFromVisualTree(e);
	}

	private void OnThemeChanged(object? sender, EventArgs e) => ApplyTheme();

	private bool IsDark => ActualThemeVariant != ThemeVariant.Light;

	private bool mShownDark = true;

	private void ApplyTheme()
	{
		if (mShownDark != IsDark)
		{
			mShownDark = IsDark;
			mColorizer.Apply(mShownText, mShownScope, mShownDark);
		}
	}

	protected override void OnDataContextChanged(EventArgs e)
	{
		base.OnDataContextChanged(e);

		if (mModel is not null)
		{
			mModel.PropertyChanged -= OnModelChanged;
		}

		mModel = DataContext as PreviewViewModel;

		if (mModel is not null)
		{
			mModel.PropertyChanged += OnModelChanged;
			ShowText();
		}
	}

	private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName is nameof(PreviewViewModel.Text) or nameof(PreviewViewModel.Scope))
		{
			ShowText();
		}
	}

	private string mShownText = "";
	private string mShownScope = "";

	private void ShowText()
	{
		if (mModel is null)
		{
			return;
		}

		var new_text = !ReferenceEquals(mShownText, mModel.Text);

		if (new_text)
		{
			mShownText = mModel.Text;
			mEditor.Document = new TextDocument(mShownText);
			mEditor.ScrollToHome();
		}

		if (new_text || mShownScope != mModel.Scope)
		{
			mShownScope = mModel.Scope;
			mShownDark = IsDark;
			mColorizer.Apply(mShownText, mShownScope, mShownDark);
		}
	}
}
