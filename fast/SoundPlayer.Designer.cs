using System.Drawing;
using System.Windows.Forms;

namespace fast {
  partial class SoundPlayer {
    /// <summary>
    /// Required designer variable.
    /// </summary>
    private System.ComponentModel.IContainer components = null;

    /// <summary>
    /// Clean up any resources being used.
    /// </summary>
    /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
    protected override void Dispose(bool disposing) {
      if (disposing && (components != null)) {
        components.Dispose();
      }
      base.Dispose(disposing);
    }

    #region Windows Form Designer generated code

    /// <summary>
    /// Required method for Designer support - do not modify
    /// the contents of this method with the code editor.
    /// </summary>
    private void InitializeComponent() {
      System.ComponentModel.ComponentResourceManager resources = new System.ComponentModel.ComponentResourceManager(typeof(SoundPlayer));
      try {
        this.axWindowsMediaPlayer1 = new AxWMPLib.AxWindowsMediaPlayer();
      } catch (System.Exception e) {
        throw e;
      }

        ((System.ComponentModel.ISupportInitialize)(this.axWindowsMediaPlayer1)).BeginInit();
      this.SuspendLayout();
      // 
      // axWindowsMediaPlayer1
      // 
      this.axWindowsMediaPlayer1.Enabled = true;
      this.axWindowsMediaPlayer1.Location = new System.Drawing.Point(0, 0);
      this.axWindowsMediaPlayer1.Name = "axWindowsMediaPlayer1";
      this.axWindowsMediaPlayer1.OcxState = ((System.Windows.Forms.AxHost.State)(resources.GetObject("axWindowsMediaPlayer1.OcxState")));
      this.axWindowsMediaPlayer1.Size = new System.Drawing.Size(1200, 773);
      this.axWindowsMediaPlayer1.TabIndex = 0;
      this.axWindowsMediaPlayer1.BackColor = Color.Black;
      // 
      // SoundPlayer
      // 
      this.AutoScaleDimensions = new System.Drawing.SizeF(6F, 12F);
      this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
      this.AutoSize = true;
      this.ControlBox = false;
      this.Controls.Add(this.axWindowsMediaPlayer1);
      this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
      this.Name = "SoundPlayer";
      this.Text = "SoundPlayer";
      this.ShowInTaskbar = false;
      //this.SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint, true);
      //this.BackColor = Color.Transparent;
      ((System.ComponentModel.ISupportInitialize)(this.axWindowsMediaPlayer1)).EndInit();

      this.ResumeLayout(false);

    }

    #endregion

   
  }
}